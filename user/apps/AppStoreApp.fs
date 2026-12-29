module AppStoreApp

// ============================================================================
// Classic Tk 8.6 App Store (Flathub + Packages/1)
//
// - Pure Model / UiEvent / UiAction / RenderCmd / HitTest core with zero BCL
//   calls and zero module-level mutables. Compiles cleanly under both
//   `dotnet fsi --define:HOST_TEST` and `rbtc --kernel --define ADDR64 --define RBT`.
// - Visual chrome mirrors os/dinah_wisp_app.fs and os/dinah_repl_app.fs
//   (#D9D9D9 gray chrome, #E2E2E2 header band with etched rule, 3D raised
//   #E4E4E4 buttons, sunken #FFFFFF entry/list panes, etched sunken status
//   bar cells, restrained neutral ink, crisp 12px-13px typography).
// - Window size: 860x580 (origin 210, 70).
// - Capability-scoped: talks strictly through injected CapRpc ("LinuxRun/1")
//   and AppManager/1 channels. Zero ambient sockets, files, or globals.
// - Zero fake/stub apps: clicking Open on a Flathub app sends `flatpak_run`
//   over LinuxRun/1 CapRpc and displays the real reply or error.
// ============================================================================

// ============================================================================
// Constants & Classic Tk 8.6 Palette (0xRRGGBB)
// ============================================================================

[<Literal>]
let StoreWinW = 860
[<Literal>]
let StoreWinH = 580
[<Literal>]
let StoreOriginX = 210
[<Literal>]
let StoreOriginY = 70

[<Literal>]
let FilterAll = 0
[<Literal>]
let FilterFlatpak = 1
[<Literal>]
let FilterNative = 2
[<Literal>]
let FilterInstalled = 3

[<Literal>]
let private HeaderH = 46
[<Literal>]
let private ToolbarHDesktop = 38
[<Literal>]
let private ToolbarHCompact = 72
[<Literal>]
let private FooterH = 28
[<Literal>]
let private ColHdrH = 28
[<Literal>]
let private RowH = 70
[<Literal>]
let private MaxQueryLen = 48

// Linux evdev key codes (0x01010000 | code)
[<Literal>]
let KeyEsc = 1
[<Literal>]
let KeyBackspace = 14
[<Literal>]
let KeyEnter = 28
[<Literal>]
let KeyUp = 103
[<Literal>]
let KeyDown = 108

// Classic Tk 8.6 palette (aligned with os/dinah_wisp_app.fs / os/dinah_repl_app.fs)
[<Literal>]
let ColWinBg = 0xD9D9D9
[<Literal>]
let ColHeaderBg = 0xE2E2E2
[<Literal>]
let ColBadgeBg = 0xDCDCDC
[<Literal>]
let ColPaneBg = 0xFFFFFF
[<Literal>]
let ColColHdrBg = 0xE4E4E4
[<Literal>]
let ColColHdrRule = 0xA8A8A8
[<Literal>]
let ColRule = 0xC8C8C8

[<Literal>]
let ColBtnFace = 0xE4E4E4
[<Literal>]
let ColBtnHover = 0xEFEFEF
[<Literal>]
let ColBtnActive = 0xCCCCCC
[<Literal>]
let ColBtnOuter = 0x555555
[<Literal>]
let ColBevelHi = 0xFFFFFF
[<Literal>]
let ColBevelSh = 0x707070

[<Literal>]
let ColSunkenOuterTL = 0x6A6A6A
[<Literal>]
let ColSunkenInnerTL = 0xA4A4A4
[<Literal>]
let ColSunkenInnerBR = 0xEAEAEA
[<Literal>]
let ColSunkenOuterBR = 0xFFFFFF
[<Literal>]
let ColCellShadow = 0x808080

[<Literal>]
let ColInk = 0x111111
[<Literal>]
let ColText = 0x333333
[<Literal>]
let ColMuted = 0x555555
[<Literal>]
let ColWhite = 0xFFFFFF

[<Literal>]
let ColTagBg = 0xEFEFEF
[<Literal>]
let ColTagBorder = 0xA0A0A0
[<Literal>]
let ColInstBg = 0xE8F5E9
[<Literal>]
let ColInstBorder = 0x1B5E20
[<Literal>]
let ColInstFg = 0x1B5E20
[<Literal>]
let ColDangerFg = 0x991B1B
[<Literal>]
let ColProgFill = 0x2B6CB0

// ============================================================================
// Pure Domain Types
// ============================================================================

type Rect =
    { X: int
      Y: int
      W: int
      H: int }

type StoreItem =
    { AppId: string
      Name: string
      Origin: string       // "Flathub" | "Packages/1"
      Category: string
      Summary: string
      Version: string
      SizeMb: int
      Capabilities: string[]
      Installed: bool }

type HitTarget =
    | HitFilter of int
    | HitSearchBox
    | HitSearchBtn
    | HitSearchClear
    | HitUpdateAll
    | HitScrollPrev
    | HitScrollNext
    | HitInstall of string
    | HitOpen of string
    | HitUninstall of string

type HitBox =
    { Target: HitTarget
      Rect: Rect
      Label: string }

type RenderCmd =
    | Clear of color: int
    | FillRect of rect: Rect * color: int
    | BevelButton of rect: Rect * fill: int * tl: int * br: int * outer: int
    | SunkenBevel of rect: Rect * fill: int
    | SunkenCell of rect: Rect * fill: int
    | EtchedHLine of x: int * y: int * w: int
    | BorderBox of rect: Rect * fill: int * border: int
    | Text of x: int * y: int * size: int * bold: bool * color: int * text: string

type UiEvent =
    | Click of x: int * y: int
    | PointerMove of x: int * y: int
    | PointerUp
    | TypeChar of char
    | Backspace
    | ClearSearch
    | SetFilter of int
    | SetSearch of string
    | SubmitSearch
    | Key of code: int * shift: bool

type UiAction =
    | SearchStore of query: string
    | InstallApp of appId: string
    | UninstallApp of appId: string
    | UpdateAllApps
    | OpenApp of appId: string * origin: string

type Model =
    { WinW: int
      WinH: int
      Items: StoreItem[]
      Filter: int
      Query: string
      SearchFocused: bool
      HoverTarget: HitTarget option
      PressedTarget: HitTarget option
      StatusText: string
      StatusOk: bool
      RpcConnected: bool
      ScrollRow: int
      InstallActive: string option
      InstallPercent: int
      InstallDetail: string }

// ============================================================================
// Pure String & Utility Helpers
// ============================================================================

let private mkRect (x: int) (y: int) (w: int) (h: int) : Rect =
    { X = x; Y = y; W = (if w < 0 then 0 else w); H = (if h < 0 then 0 else h) }

let private pointInRect (r: Rect) (x: int) (y: int) : bool =
    r.W > 0 && r.H > 0 && x >= r.X && x < r.X + r.W && y >= r.Y && y < r.Y + r.H

let private toLowerAscii (s: string) : string =
    let n = s.Length
    if n = 0 then ""
    else
        let chars = Array.zeroCreate<char> n
        for i = 0 to n - 1 do
            let c = int s.[i]
            chars.[i] <- if c >= 65 && c <= 90 then char (c + 32) else s.[i]
        System.String(chars)

let private containsSubstr (s: string) (sub: string) : bool =
    let sn = s.Length
    let subn = sub.Length
    if subn = 0 then true
    elif subn > sn then false
    else
        let mutable found = false
        let mutable i = 0
        while not found && i <= sn - subn do
            let mutable eq = true
            let mutable j = 0
            while eq && j < subn do
                if s.[i + j] <> sub.[j] then eq <- false
                j <- j + 1
            if eq then found <- true
            i <- i + 1
        found

let private splitOnChar (s: string) (sep: char) : string[] =
    let n = s.Length
    let mutable count = 1
    let mutable i = 0
    while i < n do
        if s.[i] = sep then count <- count + 1
        i <- i + 1
    let out = Array.create count ""
    let mutable idx = 0
    let mutable start = 0
    let mutable pos = 0
    while pos <= n do
        if pos = n || s.[pos] = sep then
            let len = pos - start
            out.[idx] <- if len > 0 then s.Substring(start, len) else ""
            idx <- idx + 1
            start <- pos + 1
        pos <- pos + 1
    out

let private trimSpaces (s: string) : string =
    let n = s.Length
    let mutable a = 0
    while a < n && s.[a] = ' ' do a <- a + 1
    let mutable b = n
    while b > a && s.[b - 1] = ' ' do b <- b - 1
    if a = 0 && b = n then s
    elif b <= a then ""
    else s.Substring(a, b - a)

let private parseIntSafe (s: string) : int =
    let t = trimSpaces s
    let mutable v = 0
    let mutable neg = false
    let mutable i = 0
    if t.Length > 0 && t.[0] = '-' then
        neg <- true
        i <- 1
    let mutable ok = t.Length > i
    while ok && i < t.Length do
        let c = int t.[i]
        if c >= 48 && c <= 57 then
            v <- v * 10 + (c - 48)
            i <- i + 1
        else
            ok <- false
    if ok then (if neg then -v else v) else 0

let private truncateText (s: string) (maxChars: int) : string =
    if maxChars <= 0 then ""
    elif s.Length <= maxChars then s
    elif maxChars <= 3 then s.Substring(0, maxChars)
    else s.Substring(0, maxChars - 2) + ".."

let private intToStr (v: int) : string =
    if v = 0 then "0"
    else
        let neg = v < 0
        let mutable n = if neg then -(int64 v) else int64 v
        let digits = Array.zeroCreate<char> 24
        let mutable count = 0
        while n > 0L do
            digits.[count] <- char (48 + int (n % 10L))
            count <- count + 1
            n <- n / 10L
        let out = Array.zeroCreate<char> (count + (if neg then 1 else 0))
        let mutable w = 0
        if neg then
            out.[0] <- '-'
            w <- 1
        for i = count - 1 downto 0 do
            out.[w] <- digits.[i]
            w <- w + 1
        System.String(out)

let private joinCaps (caps: string[]) : string =
    if caps.Length = 0 then ""
    else
        let mutable acc = caps.[0]
        for i = 1 to caps.Length - 1 do
            acc <- acc + ", " + caps.[i]
        acc

let private isAllowedQueryChar (c: char) : bool =
    let code = int c
    (code >= 65 && code <= 90)
    || (code >= 97 && code <= 122)
    || (code >= 48 && code <= 57)
    || code = 45 || code = 46 || code = 95 || code = 32

// ============================================================================
// Default Catalog & LinuxRun/1 Catalog Parser
// ============================================================================

let defaultItems () : StoreItem[] =
    [| { AppId = "org.gnome.Calculator"
         Name = "GNOME Calculator"
         Origin = "Flathub"
         Category = "Utilities"
         Summary = "Fast desktop calculator with scientific and programmer modes"
         Version = "47.0"
         SizeMb = 14
         Capabilities = [| "Display"; "No Net"; "No Ambient FS" |]
         Installed = false }
       { AppId = "org.gimp.GIMP"
         Name = "GIMP"
         Origin = "Flathub"
         Category = "Graphics"
         Summary = "GNU Image Manipulation Program for photo editing and design"
         Version = "2.10.38"
         SizeMb = 285
         Capabilities = [| "Display"; "Portal:Files"; "No Net" |]
         Installed = true }
       { AppId = "org.mozilla.firefox"
         Name = "Firefox"
         Origin = "Flathub"
         Category = "Internet"
         Summary = "Fast, privacy-first Wayland web browser by Mozilla"
         Version = "133.0"
         SizeMb = 248
         Capabilities = [| "Display"; "Net"; "Portal:Files" |]
         Installed = true }
       { AppId = "org.videolan.VLC"
         Name = "VLC"
         Origin = "Flathub"
         Category = "Media"
         Summary = "Open-source multimedia player for audio and video streams"
         Version = "3.0.21"
         SizeMb = 142
         Capabilities = [| "Display"; "Audio"; "Portal:Files"; "No Net" |]
         Installed = true }
       { AppId = "org.libreoffice.LibreOffice"
         Name = "LibreOffice"
         Origin = "Flathub"
         Category = "Office"
         Summary = "Writer, Calc, and Impress productivity suite"
         Version = "24.8.3"
         SizeMb = 612
         Capabilities = [| "Display"; "Portal:Files"; "No Net" |]
         Installed = true }
       { AppId = "md.obsidian.Obsidian"
         Name = "Obsidian"
         Origin = "Flathub"
         Category = "Productivity"
         Summary = "Private knowledge base over local Markdown vaults"
         Version = "1.7.7"
         SizeMb = 196
         Capabilities = [| "Display"; "Portal:Files"; "No Net" |]
         Installed = false }
       { AppId = "com.visualstudio.code"
         Name = "VS Code"
         Origin = "Flathub"
         Category = "Developer"
         Summary = "Code editor with syntax highlighting and debugging"
         Version = "1.95.3"
         SizeMb = 384
         Capabilities = [| "Display"; "Net"; "Portal:Files" |]
         Installed = false }
       { AppId = "org.gnome.TextEditor"
         Name = "Text Editor"
         Origin = "Flathub"
         Category = "Utilities"
         Summary = "Lightweight Wayland text editor for quick notes"
         Version = "47.1"
         SizeMb = 18
         Capabilities = [| "Display"; "Portal:Files"; "No Net" |]
         Installed = true }
       { AppId = "rbt.os.Notes"
         Name = "Notes"
         Origin = "Packages/1"
         Category = "Productivity"
         Summary = "Signed .rbo native scratchpad backed by scoped storage"
         Version = "1.0.0"
         SizeMb = 2
         Capabilities = [| "Display"; "Scoped Storage"; "No Net" |]
         Installed = true }
       { AppId = "rbt.os.DinahRepl"
         Name = "Dinah REPL"
         Origin = "Packages/1"
         Category = "Developer"
         Summary = "Interactive shape-cached CapRpc shell for OS services"
         Version = "1.0.0"
         SizeMb = 3
         Capabilities = [| "Display"; "CapRpc"; "No Ambient FS" |]
         Installed = true }
       { AppId = "rbt.os.Machines"
         Name = "Machines"
         Origin = "Packages/1"
         Category = "System"
         Summary = "Manage Linux, NT, and VM environments"
         Version = "1.0.0"
         SizeMb = 4
         Capabilities = [| "Display"; "Machines/1"; "No Ambient FS" |]
         Installed = true } |]

let private emptyStoreItem : StoreItem =
    { AppId = ""
      Name = ""
      Origin = ""
      Category = ""
      Summary = ""
      Version = ""
      SizeMb = 0
      Capabilities = [||]
      Installed = false }

let parseCatalogResponse (raw: string) : StoreItem[] =
    let trimmed = trimSpaces raw
    if trimmed.Length = 0 then [||]
    else
        let lines = splitOnChar raw '\n'
        let buf = Array.create lines.Length emptyStoreItem
        let mutable count = 0
        for i = 0 to lines.Length - 1 do
            let ln = trimSpaces lines.[i]
            if ln.Length > 0 then
                let cols = splitOnChar ln '\t'
                if cols.Length >= 9 then
                    let caps =
                        if cols.[7] = "-" || cols.[7].Length = 0 then [||]
                        else splitOnChar cols.[7] ','
                    buf.[count] <-
                        { AppId = cols.[0]
                          Name = cols.[1]
                          Origin = cols.[2]
                          Category = cols.[3]
                          Version = cols.[4]
                          SizeMb = parseIntSafe cols.[5]
                          Installed = (cols.[6] = "1" || cols.[6] = "true")
                          Capabilities = caps
                          Summary = cols.[8] }
                    count <- count + 1
        if count = 0 then [||]
        elif count = buf.Length then buf
        else Array.sub buf 0 count

let appManagerProfileFor (appId: string) (origin: string) : string =
    if origin = "Packages/1" then
        if appId = "rbt.os.Notes" then "pkg-notes"
        elif appId = "rbt.os.DinahRepl" then "dinah-repl"
        elif appId = "rbt.os.Machines" then "machines"
        else "app-store"
    else
        ""

let initialModel (w: int) (h: int) : Model =
    { WinW = (if w < 480 then 480 else w)
      WinH = (if h < 360 then 360 else h)
      Items = defaultItems ()
      Filter = FilterAll
      Query = ""
      SearchFocused = false
      HoverTarget = None
      PressedTarget = None
      StatusText = "Search Flathub (e.g. gimp) — System Linux starts on demand"
      StatusOk = true
      RpcConnected = false
      ScrollRow = 0
      InstallActive = None
      InstallPercent = 0
      InstallDetail = "" }

let filteredItems (m: Model) : StoreItem[] =
    if m.Items.Length = 0 then [||]
    else
        let q = toLowerAscii (trimSpaces m.Query)
        let buf = Array.create m.Items.Length m.Items.[0]
        let mutable count = 0
        for i = 0 to m.Items.Length - 1 do
            let it = m.Items.[i]
            let filterOk =
                if m.Filter = FilterFlatpak then it.Origin = "Flathub"
                elif m.Filter = FilterNative then it.Origin = "Packages/1"
                elif m.Filter = FilterInstalled then it.Installed
                else true
            let queryOk =
                if q.Length = 0 then true
                else
                    containsSubstr (toLowerAscii it.AppId) q
                    || containsSubstr (toLowerAscii it.Name) q
                    || containsSubstr (toLowerAscii it.Category) q
                    || containsSubstr (toLowerAscii it.Origin) q
                    || containsSubstr (toLowerAscii it.Summary) q
            if filterOk && queryOk then
                buf.[count] <- it
                count <- count + 1
        if count = 0 then [||]
        elif count = buf.Length then buf
        else Array.sub buf 0 count

let private setItemInstalled (items: StoreItem[]) (appId: string) (installed: bool) : StoreItem[] =
    Array.init items.Length (fun i ->
        let it = items.[i]
        if it.AppId = appId then { it with Installed = installed } else it)

let private findItem (items: StoreItem[]) (appId: string) : StoreItem option =
    let mutable found = None
    let mutable i = 0
    while found.IsNone && i < items.Length do
        if items.[i].AppId = appId then found <- Some items.[i]
        i <- i + 1
    found

// Honest RPC reply application helpers (never fake success on error/offline)
let applyCatalogReply (m: Model) (raw: string) : Model =
    let parsed = parseCatalogResponse raw
    { m with
        Items = parsed
        RpcConnected = true
        StatusText = intToStr parsed.Length + " apps loaded from LinuxRun/1"
        StatusOk = true }

let applyRpcError (m: Model) (verb: string) (code: int) : Model =
    { m with
        StatusText = verb + " error (" + intToStr code + ")"
        StatusOk = false }

let applyRpcDisconnected (m: Model) (verb: string) : Model =
    { m with
        RpcConnected = false
        StatusText = verb + " unavailable: LinuxRun/1 disconnected"
        StatusOk = false }

let private formatStatusReply (prefix: string) (fallback: string) (reply: string) : string =
    if reply.Length = 0 then fallback
    else
        let parts = splitOnChar reply '\t'
        if parts.Length >= 2 && parts.[1].Length > 0 then prefix + " " + parts.[1]
        else reply

let applyInstallReply (m: Model) (appId: string) (reply: string) : Model =
    let msg = formatStatusReply "Installed" ("Installed " + appId) reply
    { m with
        Items = setItemInstalled m.Items appId true
        RpcConnected = true
        StatusText = msg
        StatusOk = true }

let applyUninstallReply (m: Model) (appId: string) (reply: string) : Model =
    let msg = formatStatusReply "Removed" ("Removed " + appId) reply
    { m with
        Items = setItemInstalled m.Items appId false
        RpcConnected = true
        StatusText = msg
        StatusOk = true }

let applyUpdateReply (m: Model) (reply: string) : Model =
    let msg = if reply.Length > 0 then reply else "Update complete"
    { m with
        RpcConnected = true
        StatusText = msg
        StatusOk = true }

let applyOpenReply (m: Model) (appId: string) (reply: string) : Model =
    let msg = if reply.Length > 0 then reply else "flatpak_run ok: " + appId
    { m with
        RpcConnected = true
        StatusText = msg
        StatusOk = true }

let beginInstallProgress (m: Model) (appId: string) : Model =
    { m with
        InstallActive = Some appId
        InstallPercent = 0
        InstallDetail = "Connecting to Flathub..."
        StatusText = "Downloading & installing " + appId + "..."
        StatusOk = true }

let applyInstallProgress (m: Model) (raw: string) : Model * bool * int =
    let cols = splitOnChar raw '\t'
    let rawPct = if cols.Length >= 1 then parseIntSafe cols.[0] else m.InstallPercent
    let pct = if rawPct < 0 then 0 elif rawPct > 100 then 100 else rawPct
    let doneFlag = if cols.Length >= 2 then parseIntSafe cols.[1] else 0
    let exitCode = if cols.Length >= 3 then parseIntSafe cols.[2] else 0
    let detail = if cols.Length >= 4 && cols.[3].Length > 0 then cols.[3] else m.InstallDetail
    let status =
        if detail.Length > 0 then detail
        else "Downloading " + intToStr pct + "%..."
    let m1 =
        { m with
            InstallPercent = pct
            InstallDetail = detail
            RpcConnected = true
            StatusText = status
            StatusOk = (doneFlag = 0 || exitCode = 0) }
    m1, (doneFlag <> 0), exitCode

let markItemInstalled (m: Model) (appId: string) : Model =
    { m with Items = setItemInstalled m.Items appId true }

let finishInstallProgress (m: Model) : Model =
    { m with
        InstallActive = None
        InstallPercent = 0
        InstallDetail = "" }

// ============================================================================
// Pure Layout & Classic Tk 8.6 Render Command Generation
// ============================================================================

let private maxInt (a: int) (b: int) : int = if a >= b then a else b
let private minInt (a: int) (b: int) : int = if a <= b then a else b

let private drawTkButton
    (hits: HitBox list)
    (cmds: RenderCmd list)
    (hover: HitTarget option)
    (pressed: HitTarget option)
    (target: HitTarget)
    (r: Rect)
    (isActive: bool)
    (fg: int)
    (bold: bool)
    (fontSize: int)
    (label: string)
    (hitLabel: string)
    : HitBox list * RenderCmd list =
    if r.W <= 0 || r.H <= 0 then hits, cmds
    else
        let isSunken = isActive || pressed = Some target
        let isHovered = (not isSunken) && hover = Some target
        let face =
            if isSunken then ColBtnActive
            elif isHovered then ColBtnHover
            else ColBtnFace
        let tl = if isSunken then ColBevelSh else ColBevelHi
        let br = if isSunken then ColBevelHi else ColBevelSh
        let off = if isSunken then 1 else 0
        let approxW = label.Length * ((fontSize * 56) / 100)
        let tx = r.X + maxInt 5 ((r.W - approxW) / 2) + off
        let ty = r.Y + (r.H * 66) / 100 + off
        let hb = { Target = target; Rect = r; Label = hitLabel }
        let c1 = BevelButton(r, face, tl, br, ColBtnOuter)
        let c2 = Text(tx, ty, fontSize, bold, fg, label)
        hb :: hits, c2 :: c1 :: cmds

let private drawBadge
    (cmds: RenderCmd list)
    (r: Rect)
    (bg: int)
    (border: int)
    (fg: int)
    (bold: bool)
    (label: string)
    : RenderCmd list =
    if r.W <= 4 || r.H <= 4 then cmds
    else
        let approxW = label.Length * 7
        let tx = r.X + maxInt 5 ((r.W - approxW) / 2)
        let ty = r.Y + (r.H * 72) / 100
        Text(tx, ty, 12, bold, fg, label)
        :: BorderBox(r, bg, border)
        :: cmds

let private visibleRowCapacity (winW: int) (winH: int) : int =
    let w = maxInt 480 winW
    let h = maxInt 360 winH
    let toolbarH = if w < 640 then ToolbarHCompact else ToolbarHDesktop
    let footerY = h - FooterH
    let paneY = HeaderH + toolbarH + 6
    let paneH = maxInt 80 (footerY - paneY - 8)
    let listH = maxInt RowH (paneH - 4 - ColHdrH)
    maxInt 1 (listH / RowH)

let layoutAndRender (m: Model) : HitBox list * RenderCmd list =
    let w = maxInt 480 m.WinW
    let h = maxInt 360 m.WinH
    let pad = 10
    let compact = w < 640
    let toolbarH = if compact then ToolbarHCompact else ToolbarHDesktop
    let footerY = h - FooterH

    let mutable hits : HitBox list = []
    let mutable cmds : RenderCmd list = []

    // Window background (#D9D9D9)
    cmds <- Clear ColWinBg :: cmds

    // ------------------------------------------------------------------------
    // Header band (#E2E2E2) with etched horizontal rule
    // ------------------------------------------------------------------------
    cmds <- FillRect(mkRect 0 0 w HeaderH, ColHeaderBg) :: cmds
    cmds <- EtchedHLine(0, HeaderH - 2, w) :: cmds
    cmds <- Text(pad + 2, 28, 13, true, ColInk, "App Store") :: cmds

    let updW = 96
    let updH = 28
    let updR = mkRect (w - pad - updW) 8 updW updH
    let badgeX = pad + 88
    let badgeW = if compact then 156 else 224
    if badgeX + badgeW + 10 <= updR.X then
        let bTxt = if compact then "Flathub + Pkg/1" else "Flathub + Packages/1 · Tk 8.6"
        cmds <- SunkenCell(mkRect badgeX 10 badgeW 24, ColBadgeBg) :: cmds
        cmds <- Text(badgeX + 8, 27, 12, false, ColText, bTxt) :: cmds

    let h1, c1 =
        drawTkButton hits cmds m.HoverTarget m.PressedTarget HitUpdateAll updR false ColInk true 12 "Update All" "update_all"
    hits <- h1
    cmds <- c1

    // ------------------------------------------------------------------------
    // Toolbar row: classic Tk 3D filter tabs + sunken white search entry
    // ------------------------------------------------------------------------
    let barY = HeaderH + 6
    let ctrlH = 28
    let tabWidths =
        if compact then [| 44; 66; 60; 76 |]
        else [| 54; 76; 70; 88 |]
    let tabLabels = [| "All"; "Flatpak"; "Native"; "Installed" |]
    let tabIds = [| FilterAll; FilterFlatpak; FilterNative; FilterInstalled |]
    let mutable tx = pad
    for i = 0 to 3 do
        let tr = mkRect tx barY tabWidths.[i] ctrlH
        let isActive = m.Filter = tabIds.[i]
        let ht, ct =
            drawTkButton hits cmds m.HoverTarget m.PressedTarget (HitFilter tabIds.[i]) tr isActive ColInk isActive 12 tabLabels.[i] tabLabels.[i]
        hits <- ht
        cmds <- ct
        tx <- tx + tabWidths.[i] + 4

    // Search bar + Search & Clear raised buttons (same row on desktop, second row on compact)
    let sBarY = if compact then barY + ctrlH + 6 else barY
    let clrW = 58
    let sBtnW = 68
    let clrR = mkRect (w - pad - clrW) sBarY clrW ctrlH
    let sBtnR = mkRect (clrR.X - 4 - sBtnW) sBarY sBtnW ctrlH
    let searchX = if compact then pad else tx + 8
    let searchW = maxInt 72 (sBtnR.X - 6 - searchX)
    let searchR = mkRect searchX sBarY searchW ctrlH

    cmds <- SunkenBevel(searchR, ColPaneBg) :: cmds
    let maxQueryChars = maxInt 8 ((searchW - 18) / 7)
    if m.Query.Length = 0 then
        let placeholder = if m.SearchFocused then "|" else (if compact then "Search..." else "Search apps (e.g. calc, gimp)...")
        let pCol = if m.SearchFocused then ColInk else ColMuted
        cmds <- Text(searchR.X + 8, searchR.Y + 19, 12, false, pCol, truncateText placeholder maxQueryChars) :: cmds
    else
        let shown = m.Query + (if m.SearchFocused then "|" else "")
        cmds <- Text(searchR.X + 8, searchR.Y + 19, 12, false, ColInk, truncateText shown maxQueryChars) :: cmds
    hits <- { Target = HitSearchBox; Rect = searchR; Label = "search" } :: hits

    let hs, cs =
        drawTkButton hits cmds m.HoverTarget m.PressedTarget HitSearchBtn sBtnR false ColInk true 12 "Search" "search_btn"
    hits <- hs
    cmds <- cs
    let hc, cc =
        drawTkButton hits cmds m.HoverTarget m.PressedTarget HitSearchClear clrR false ColInk false 12 "Clear" "clear"
    hits <- hc
    cmds <- cc

    // ------------------------------------------------------------------------
    // Application list pane (sunken white #FFFFFF)
    // ------------------------------------------------------------------------
    let progH = if m.InstallActive.IsSome then 38 else 0
    let paneX = pad
    let paneY = HeaderH + toolbarH + 6
    let paneW = w - pad * 2
    let paneH = maxInt 80 (footerY - progH - paneY - 8)
    cmds <- SunkenBevel(mkRect paneX paneY paneW paneH, ColPaneBg) :: cmds

    let inX = paneX + 2
    let inY = paneY + 2
    let inW = paneW - 4
    let inH = paneH - 4

    let visible = filteredItems m
    let visCap = visibleRowCapacity w h
    let maxScroll = maxInt 0 (visible.Length - visCap)
    let startIdx =
        if m.ScrollRow < 0 then 0
        elif m.ScrollRow > maxScroll then maxScroll
        else m.ScrollRow

    // Column header strip
    cmds <- FillRect(mkRect inX inY inW ColHdrH, ColColHdrBg) :: cmds
    cmds <- FillRect(mkRect inX inY inW 1, ColWhite) :: cmds
    cmds <- FillRect(mkRect inX (inY + ColHdrH - 1) inW 1, ColColHdrRule) :: cmds

    let endIdx = minInt visible.Length (startIdx + visCap)
    let countTxt =
        if visible.Length = 0 then "0 shown"
        else intToStr (startIdx + 1) + "-" + intToStr endIdx + " of " + intToStr visible.Length
    cmds <- Text(inX + 12, inY + 18, 12, true, ColText, "APPLICATION · ORIGIN · SUMMARY") :: cmds
    if visible.Length > visCap then
        let nextR = mkRect (inX + inW - 56) (inY + 3) 48 22
        let prevR = mkRect (nextR.X - 52) (inY + 3) 48 22
        let hp, cp = drawTkButton hits cmds m.HoverTarget m.PressedTarget HitScrollPrev prevR false ColInk false 12 "Prev" "prev"
        hits <- hp; cmds <- cp
        let hn, cn = drawTkButton hits cmds m.HoverTarget m.PressedTarget HitScrollNext nextR false ColInk false 12 "Next" "next"
        hits <- hn; cmds <- cn
        cmds <- Text(prevR.X - 98, inY + 18, 12, false, ColMuted, countTxt) :: cmds
    else
        cmds <- Text(inX + inW - 92, inY + 18, 12, false, ColMuted, countTxt) :: cmds

    // Rows
    let rowStartY = inY + ColHdrH
    let rowLimitY = inY + inH

    if visible.Length = 0 then
        if m.Items.Length = 0 && m.Query.Length = 0 then
            cmds <- Text(inX + 16, rowStartY + 34, 13, true, ColInk, "Search Flathub above") :: cmds
            cmds <- Text(inX + 16, rowStartY + 56, 12, false, ColMuted, "The System Linux starts lazily on first search, install, or launch.") :: cmds
        else
            cmds <- Text(inX + 16, rowStartY + 34, 13, true, ColInk, "No matching applications") :: cmds
            cmds <- Text(inX + 16, rowStartY + 56, 12, false, ColMuted, "Try clearing the search query or switching filter tabs.") :: cmds
    else
        let mutable cy = rowStartY
        let mutable i = startIdx
        while i < visible.Length && cy + RowH <= rowLimitY + 2 do
            let it = visible.[i]
            let isFlatpak = it.Origin = "Flathub"

            // Crisp hairline separator rule
            cmds <- FillRect(mkRect inX (cy + RowH - 1) inW 1, ColRule) :: cmds

            // Right-side 3D raised Tk 8.6 action buttons
            let btnH = 28
            let by = cy + (RowH - btnH) / 2
            let rightEdge = inX + inW - 12
            let textLimitX =
                if not it.Installed then rightEdge - 92
                elif isFlatpak then rightEdge - 170
                else rightEdge - 88
            let maxTextW = maxInt 120 (textLimitX - (inX + 12))

            if not it.Installed then
                let instR = mkRect (rightEdge - 80) by 80 btnH
                if m.InstallActive = Some it.AppId then
                    let pctLbl = intToStr m.InstallPercent + "%"
                    cmds <- SunkenBevel(instR, ColBtnActive) :: cmds
                    cmds <- Text(instR.X + 24, instR.Y + 19, 12, true, ColInk, pctLbl) :: cmds
                else
                    let hBtn, cBtn =
                        drawTkButton hits cmds m.HoverTarget m.PressedTarget (HitInstall it.AppId) instR false ColInk true 12 "Install" ("install:" + it.AppId)
                    hits <- hBtn; cmds <- cBtn
            else
                let openR = mkRect (rightEdge - 74) by 74 btnH
                let hOpen, cOpen =
                    drawTkButton hits cmds m.HoverTarget m.PressedTarget (HitOpen it.AppId) openR false ColInk true 12 "Open" ("open:" + it.AppId)
                hits <- hOpen; cmds <- cOpen
                if isFlatpak then
                    let remR = mkRect (openR.X - 6 - 80) by 80 btnH
                    let hRem, cRem =
                        drawTkButton hits cmds m.HoverTarget m.PressedTarget (HitUninstall it.AppId) remR false ColDangerFg true 12 "Remove" ("uninstall:" + it.AppId)
                    hits <- hRem; cmds <- cRem

            // Line 1: App Name + subtle bordered Origin tag + INSTALLED badge + Version/Size
            let tx0 = inX + 12
            cmds <- Text(tx0, cy + 22, 13, true, ColInk, truncateText it.Name 28) :: cmds
            let originX = tx0 + minInt 190 (it.Name.Length * 8 + 14)
            let origW = if isFlatpak then 66 else 88
            if originX + origW <= textLimitX then
                cmds <- drawBadge cmds (mkRect originX (cy + 7) origW 20) ColTagBg ColTagBorder ColText false it.Origin
            let afterOrigX = originX + origW + 6
            let instW = 86
            let afterBadgesX =
                if it.Installed && afterOrigX + instW <= textLimitX then
                    cmds <- drawBadge cmds (mkRect afterOrigX (cy + 7) instW 20) ColInstBg ColInstBorder ColInstFg true "INSTALLED"
                    afterOrigX + instW + 8
                else
                    afterOrigX + 2
            let metaTxt =
                if it.SizeMb > 0 then "v" + it.Version + " · " + intToStr it.SizeMb + " MB"
                else "v" + it.Version
            let metaW = metaTxt.Length * 7
            if afterBadgesX + metaW <= textLimitX then
                cmds <- Text(afterBadgesX, cy + 22, 12, false, ColMuted, metaTxt) :: cmds

            // Line 2: Summary
            let sumMaxChars = maxInt 18 (maxTextW / 7)
            cmds <- Text(tx0, cy + 43, 12, false, ColText, truncateText it.Summary sumMaxChars) :: cmds

            // Line 3: App ID + capabilities in restrained neutral ink
            let capStr = joinCaps it.Capabilities
            let detailLine = if capStr.Length > 0 then it.AppId + "  ·  " + capStr else it.AppId
            cmds <- Text(tx0, cy + 61, 12, false, ColMuted, truncateText detailLine sumMaxChars) :: cmds

            cy <- cy + RowH
            i <- i + 1

    // ------------------------------------------------------------------------
    // Real Tk 8.6 sunken install progress bar (visible only during install)
    // ------------------------------------------------------------------------
    match m.InstallActive with
    | Some activeId ->
        let pbY = footerY - progH
        cmds <- FillRect(mkRect 0 pbY w progH, ColWinBg) :: cmds
        cmds <- EtchedHLine(0, pbY, w) :: cmds
        let activeName =
            match findItem m.Items activeId with
            | Some it -> it.Name
            | None -> activeId
        let lbl = "Installing " + truncateText activeName 18 + ":"
        let lblW = lbl.Length * 7 + 12
        cmds <- Text(pad + 2, pbY + 23, 12, true, ColInk, lbl) :: cmds
        let troughX = pad + lblW
        let troughW = if compact then 140 else 240
        let troughH = 18
        let troughY = pbY + 10
        cmds <- SunkenBevel(mkRect troughX troughY troughW troughH, ColPaneBg) :: cmds
        let pctClamped = maxInt 0 (minInt 100 m.InstallPercent)
        let fillW = ((troughW - 4) * pctClamped) / 100
        if fillW > 0 then
            cmds <- FillRect(mkRect (troughX + 2) (troughY + 2) fillW (troughH - 4), ColProgFill) :: cmds
        let pctTxt = intToStr pctClamped + "%"
        let infoX = troughX + troughW + 10
        cmds <- Text(infoX, pbY + 23, 12, true, ColInk, pctTxt) :: cmds
        let detX = infoX + 42
        let detMax = maxInt 10 ((w - pad - detX) / 7)
        if m.InstallDetail.Length > 0 && detX + 40 < w - pad then
            cmds <- Text(detX, pbY + 23, 12, false, ColMuted, truncateText m.InstallDetail detMax) :: cmds
    | None -> ()

    // ------------------------------------------------------------------------
    // Etched sunken status bar at bottom
    // ------------------------------------------------------------------------
    cmds <- FillRect(mkRect 0 footerY w FooterH, ColWinBg) :: cmds
    cmds <- EtchedHLine(0, footerY, w) :: cmds
    let cellY = footerY + 4
    let cellH = FooterH - 7
    let rightW = if compact then 132 else 166
    let leftW = maxInt 100 (w - rightW - 12)
    cmds <- SunkenCell(mkRect 4 cellY leftW cellH, ColWinBg) :: cmds
    let stFg = if m.StatusOk then ColText else ColDangerFg
    let stMaxChars = maxInt 16 ((leftW - 14) / 7)
    let stClean =
        let parts = splitOnChar m.StatusText '\t'
        if parts.Length <= 1 then m.StatusText
        else
            let mutable acc = parts.[0]
            for pi = 1 to parts.Length - 1 do
                acc <- acc + " " + parts.[pi]
            acc
    cmds <- Text(11, cellY + 15, 12, false, stFg, truncateText stClean stMaxChars) :: cmds

    let rx = 4 + leftW + 4
    cmds <- SunkenCell(mkRect rx cellY rightW cellH, ColWinBg) :: cmds
    let rpcLbl = if m.RpcConnected then "LinuxRun/1 live" else "Offline (no RPC)"
    let rpcFg = if m.RpcConnected then ColInstFg else ColMuted
    cmds <- Text(rx + 8, cellY + 15, 12, true, rpcFg, rpcLbl) :: cmds

    List.rev hits, List.rev cmds

let hitTest (m: Model) (x: int) (y: int) : HitBox option =
    let hits, _ = layoutAndRender m
    let rec findLast (xs: HitBox list) (acc: HitBox option) =
        match xs with
        | [] -> acc
        | h :: rest ->
            if pointInRect h.Rect x y then findLast rest (Some h)
            else findLast rest acc
    findLast hits None

let private applyTarget (m: Model) (target: HitTarget) : Model * UiAction list =
    match target with
    | HitFilter fid ->
        { m with Filter = fid; ScrollRow = 0; StatusText = "Filter updated"; StatusOk = true }, []
    | HitSearchBox ->
        { m with SearchFocused = true }, []
    | HitSearchBtn ->
        { m with ScrollRow = 0; StatusText = "Searching: " + m.Query; StatusOk = true },
        [ SearchStore m.Query ]
    | HitSearchClear ->
        { m with Query = ""; ScrollRow = 0; SearchFocused = true; StatusText = "Search cleared"; StatusOk = true },
        [ SearchStore "" ]
    | HitUpdateAll ->
        { m with StatusText = "Checking Flatpak updates..."; StatusOk = true },
        [ UpdateAllApps ]
    | HitScrollPrev ->
        let nextRow = maxInt 0 (m.ScrollRow - 1)
        { m with ScrollRow = nextRow }, []
    | HitScrollNext ->
        let vis = filteredItems m
        let cap = visibleRowCapacity m.WinW m.WinH
        let maxScroll = maxInt 0 (vis.Length - cap)
        let nextRow = minInt maxScroll (m.ScrollRow + 1)
        { m with ScrollRow = nextRow }, []
    | HitInstall appId ->
        let name = match findItem m.Items appId with Some it -> it.Name | None -> appId
        { m with StatusText = "Installing " + name + "..."; StatusOk = true },
        [ InstallApp appId ]
    | HitUninstall appId ->
        let name = match findItem m.Items appId with Some it -> it.Name | None -> appId
        { m with StatusText = "Removing " + name + "..."; StatusOk = true },
        [ UninstallApp appId ]
    | HitOpen appId ->
        let origin = match findItem m.Items appId with Some it -> it.Origin | None -> "Flathub"
        let name = match findItem m.Items appId with Some it -> it.Name | None -> appId
        { m with StatusText = "Opening " + name + "..."; StatusOk = true },
        [ OpenApp(appId, origin) ]

let update (m: Model) (ev: UiEvent) : Model * UiAction list =
    match ev with
    | Click(x, y) ->
        match hitTest m x y with
        | None -> { m with SearchFocused = false; PressedTarget = None }, []
        | Some hb ->
            let m0 =
                match hb.Target with
                | HitSearchBox | HitSearchClear | HitSearchBtn -> { m with PressedTarget = Some hb.Target }
                | _ -> { m with SearchFocused = false; PressedTarget = Some hb.Target }
            applyTarget m0 hb.Target
    | PointerMove(x, y) ->
        let hv =
            match hitTest m x y with
            | Some hb -> Some hb.Target
            | None -> None
        if hv = m.HoverTarget then m, []
        else { m with HoverTarget = hv }, []
    | PointerUp ->
        if m.PressedTarget.IsNone then m, []
        else { m with PressedTarget = None }, []
    | TypeChar ch ->
        if m.Query.Length < MaxQueryLen && isAllowedQueryChar ch then
            let nq = m.Query + string ch
            { m with Query = nq; ScrollRow = 0; SearchFocused = true; StatusText = "Search: " + nq; StatusOk = true },
            [ SearchStore nq ]
        else m, []
    | Backspace ->
        if m.Query.Length > 0 then
            let nq = m.Query.Substring(0, m.Query.Length - 1)
            { m with Query = nq; ScrollRow = 0; StatusText = (if nq.Length = 0 then "All apps" else "Search: " + nq); StatusOk = true },
            [ SearchStore nq ]
        else m, []
    | ClearSearch ->
        { m with Query = ""; ScrollRow = 0; StatusText = "Search cleared"; StatusOk = true },
        [ SearchStore "" ]
    | SetFilter fid ->
        applyTarget m (HitFilter fid)
    | SetSearch q ->
        let nq = if q.Length > MaxQueryLen then q.Substring(0, MaxQueryLen) else q
        { m with Query = nq; ScrollRow = 0; StatusText = "Search: " + nq; StatusOk = true },
        [ SearchStore nq ]
    | SubmitSearch ->
        m, [ SearchStore m.Query ]
    | Key(code, _shift) ->
        if code = KeyEsc then
            if m.Query.Length > 0 then
                { m with Query = ""; SearchFocused = false; ScrollRow = 0 }, [ SearchStore "" ]
            else
                { m with SearchFocused = false }, []
        elif code = KeyBackspace && m.SearchFocused then
            if m.Query.Length > 0 then
                let nq = m.Query.Substring(0, m.Query.Length - 1)
                { m with Query = nq; ScrollRow = 0 }, [ SearchStore nq ]
            else m, []
        elif code = KeyEnter && m.SearchFocused then
            m, [ SearchStore m.Query ]
        elif code = KeyUp then
            applyTarget m HitScrollPrev
        elif code = KeyDown then
            applyTarget m HitScrollNext
        else m, []

let private findHitRect (hits: HitBox list) (pred: HitTarget -> bool) : Rect option =
    let mutable found = None
    for h in hits do
        if found.IsNone && pred h.Target then found <- Some h.Rect
    found

let searchBoxRect (m: Model) : Rect option =
    let hits, _ = layoutAndRender m
    findHitRect hits (function HitSearchBox -> true | _ -> false)

let card0ActionRect (m: Model) : Rect option =
    let hits, _ = layoutAndRender m
    findHitRect hits (function HitInstall _ | HitOpen _ -> true | _ -> false)

// ============================================================================
// Kernel / Dinah-Wisp Adapter (#if !HOST_TEST)
// ============================================================================

#if !HOST_TEST
type private UiRect = Rect

open Units
open Base
open Page
open Ipc
open Proc
open RawSurface
open Rbt.Renderer
open Rbt.Renderer.Types

type Env =
    { RpcClient: CapRpc.Channel option
      InstallRing: int
      AppMgr: AppManager.Client
      FontsBuf: FrozenBuf }

[<Literal>]
let private BtnLeftDown = 0x03010110
[<Literal>]
let private BtnLeftUp = 0x03000110
[<Literal>]
let private FocusOut = 0x05000000

let private toColor (hex: int) : Color =
    Color.rgb (byte ((hex >>> 16) &&& 0xFF)) (byte ((hex >>> 8) &&& 0xFF)) (byte (hex &&& 0xFF))

let private rectCmd (r: UiRect) (hex: int) : Cmd =
    Cmd.FillRect(rect (float r.X) (float r.Y) (float r.W) (float r.H), toColor hex)

let private toRendererCmds (regFonts: Text.FontData list) (boldFonts: Text.FontData list) (items: RenderCmd list) : Cmd list =
    let mutable out : Cmd list = []
    for item in items do
        match item with
        | RenderCmd.Clear hex ->
            out <- Cmd.Clear(toColor hex) :: out
        | RenderCmd.FillRect(r, hex) ->
            if r.W > 0 && r.H > 0 then
                out <- rectCmd r hex :: out
        | RenderCmd.BevelButton(r, fill, tl, br, outer) ->
            if r.W >= 4 && r.H >= 4 then
                out <- rectCmd r outer :: out
                out <- rectCmd (mkRect (r.X + 1) (r.Y + 1) (r.W - 2) (r.H - 2)) fill :: out
                out <- rectCmd (mkRect (r.X + 1) (r.Y + 1) (r.W - 2) 1) tl :: out
                out <- rectCmd (mkRect (r.X + 1) (r.Y + 1) 1 (r.H - 2)) tl :: out
                out <- rectCmd (mkRect (r.X + 1) (r.Y + r.H - 2) (r.W - 2) 1) br :: out
                out <- rectCmd (mkRect (r.X + r.W - 2) (r.Y + 1) 1 (r.H - 2)) br :: out
        | RenderCmd.SunkenBevel(r, fill) ->
            if r.W >= 6 && r.H >= 6 then
                out <- rectCmd r fill :: out
                out <- rectCmd (mkRect r.X r.Y r.W 1) ColSunkenOuterTL :: out
                out <- rectCmd (mkRect r.X r.Y 1 r.H) ColSunkenOuterTL :: out
                out <- rectCmd (mkRect (r.X + 1) (r.Y + 1) (r.W - 2) 1) ColSunkenInnerTL :: out
                out <- rectCmd (mkRect (r.X + 1) (r.Y + 1) 1 (r.H - 2)) ColSunkenInnerTL :: out
                out <- rectCmd (mkRect r.X (r.Y + r.H - 1) r.W 1) ColSunkenOuterBR :: out
                out <- rectCmd (mkRect (r.X + r.W - 1) r.Y 1 r.H) ColSunkenOuterBR :: out
                out <- rectCmd (mkRect (r.X + 1) (r.Y + r.H - 2) (r.W - 2) 1) ColSunkenInnerBR :: out
                out <- rectCmd (mkRect (r.X + r.W - 2) (r.Y + 1) 1 (r.H - 2)) ColSunkenInnerBR :: out
        | RenderCmd.SunkenCell(r, fill) ->
            if r.W >= 4 && r.H >= 4 then
                out <- rectCmd r fill :: out
                out <- rectCmd (mkRect r.X r.Y r.W 1) ColCellShadow :: out
                out <- rectCmd (mkRect r.X r.Y 1 r.H) ColCellShadow :: out
                out <- rectCmd (mkRect r.X (r.Y + r.H - 1) r.W 1) ColWhite :: out
                out <- rectCmd (mkRect (r.X + r.W - 1) r.Y 1 r.H) ColWhite :: out
        | RenderCmd.EtchedHLine(x, y, lw) ->
            if lw > 0 then
                out <- rectCmd (mkRect x y lw 1) ColCellShadow :: out
                out <- rectCmd (mkRect x (y + 1) lw 1) ColWhite :: out
        | RenderCmd.BorderBox(r, fill, border) ->
            if r.W >= 4 && r.H >= 4 then
                out <- rectCmd r border :: out
                out <- rectCmd (mkRect (r.X + 1) (r.Y + 1) (r.W - 2) (r.H - 2)) fill :: out
        | RenderCmd.Text(x, y, size, bold, hex, txt) ->
            if txt.Length > 0 then
                let fonts = if bold then boldFonts else regFonts
                let runs = Text.layoutWithFallback fonts (float size) txt
                out <- Cmd.DrawGlyphs(vec2 (float x) (float y), runs, Solid(toColor hex)) :: out
    List.rev out

let private loadUiFonts (fontsBuf: FrozenBuf) : Text.FontData list * Text.FontData list =
    let fallback () =
        let notoReg = NotoSans.regular ()
        let notoBold = NotoSans.bold ()
        [ notoReg; notoBold ], [ notoBold; notoReg ]
    if fontsBuf = noFrozenBuf || not (bufFrozenTake fontsBuf) then
        fallback ()
    else
        let result =
            match Fonts.openCatalog fontsBuf with
            | None -> fallback ()
            | Some cat ->
                let view = Fonts.grant cat (Fonts.filterByGenerics [Fonts.SansSerif])
                match Fonts.desktopFace view false with
                | None -> fallback ()
                | Some regInfo ->
                    match Fonts.readFace view regInfo.Handle with
                    | None -> fallback ()
                    | Some regBytes ->
                        let registry = WebFont.create ()
                        let rh = WebFont.register registry regBytes
                        if rh < 3 then fallback ()
                        else
                            match WebFont.scalableFace registry rh with
                            | None -> fallback ()
                            | Some regFace ->
                                let boldFace =
                                    match Fonts.desktopFace view true with
                                    | Some bi ->
                                        match Fonts.readFace view bi.Handle with
                                        | Some bb ->
                                            let bh = WebFont.register registry bb
                                            if bh >= 3 then WebFont.scalableFace registry bh |> Option.defaultValue regFace
                                            else regFace
                                        | None -> regFace
                                    | None -> regFace
                                [ regFace; boldFace; NotoSans.regular () ], [ boldFace; regFace; NotoSans.bold () ]
        bufFrozenRelease fontsBuf
        result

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
    | 30 -> Some (if shift then 'A' else 'a')
    | 31 -> Some (if shift then 'S' else 's')
    | 32 -> Some (if shift then 'D' else 'd')
    | 33 -> Some (if shift then 'F' else 'f')
    | 34 -> Some (if shift then 'G' else 'g')
    | 35 -> Some (if shift then 'H' else 'h')
    | 36 -> Some (if shift then 'J' else 'j')
    | 37 -> Some (if shift then 'K' else 'k')
    | 38 -> Some (if shift then 'L' else 'l')
    | 44 -> Some (if shift then 'Z' else 'z')
    | 45 -> Some (if shift then 'X' else 'x')
    | 46 -> Some (if shift then 'C' else 'c')
    | 47 -> Some (if shift then 'V' else 'v')
    | 48 -> Some (if shift then 'B' else 'b')
    | 49 -> Some (if shift then 'N' else 'n')
    | 50 -> Some (if shift then 'M' else 'm')
    | 52 -> Some '.'
    | 57 -> Some ' '
    | _ -> None

let private putRect (label: string) (rOpt: UiRect option) =
    match rOpt with
    | Some r ->
        putS " "; putS label; putS "=("
        putd r.X; putS ","; putd r.Y; putS ","; putd r.W; putS ","; putd r.H; putS ")"
    | None -> ()

let private runStore (gpuPort: GpuPort, winW: int, winH: int, rpcChannelOpt: CapRpc.Channel option, installRing: int, appMgr: AppManager.Client, fontsBuf: FrozenBuf) =
    bufCapStrict ()
    let safeW = max 480 winW
    let safeH = max 360 winH
    let (regFonts, boldFonts) = loadUiFonts fontsBuf
    let rpcOpt = Option.map CapRpc.root rpcChannelOpt
    match RawSurface.openClient gpuPort safeW safeH with
    | None ->
        putS "[APP-STORE] FAIL window open\n"
        AppManager.closeClient appMgr
        Option.iter (fun rpc -> CapRpc.release rpc |> ignore) rpcOpt
    | Some surface ->
        let raster = Raster.create ()
        let mutable model =
            { initialModel safeW safeH with
                Items = [||]
                RpcConnected = rpcOpt.IsSome
                StatusText =
                    if rpcOpt.IsSome then "Search Flathub (e.g. gimp) — System Linux starts on demand"
                    else "Offline: LinuxRun/1 disconnected" }
        let refreshCatalog (query: string) =
            match rpcOpt with
            | Some rpc ->
                match CapRpc.byName rpc "store_search" (CapRpc.Text query) with
                | CapRpc.Text raw ->
                    model <- applyCatalogReply model raw
                    putS "[APP-STORE] search="; putS query; putS " count="; putd model.Items.Length; nl ()
                | CapRpc.Error code ->
                    putS "[APP-STORE] store_search err="; putd code; nl ()
                    model <- applyRpcError model "store_search" code
                | _ ->
                    model <- { model with StatusText = "store_search unexpected reply"; StatusOk = false }
            | None ->
                putS "[APP-STORE] search="; putS query; putS " (offline)\n"
                model <- applyRpcDisconnected model "store_search"

        // Do not call store_search on open: the System Linux starts lazily
        // on the first user search / install / update / open request.

        let present () =
            let _, cmds = layoutAndRender model
            let rcmds = toRendererCmds regFonts boldFonts cmds
            raster.Init safeW safeH
            raster.Submit rcmds
            let frame = raster.Finish ()
            RawSurface.presentWith surface (fun h length ->
                RawSurface.copyPixels h frame.Px (length / 4)) |> ignore

        present ()
        putS "[APP-STORE] ready"
        putRect "search" (searchBoxRect model)
        putRect "card0_btn" (card0ActionRect model)
        nl ()

        let mutable pointerX = 0
        let mutable pointerY = 0
        let mutable running = true
        // The provider consumes the coalesced token under the same lock as
        // the snapshot. The local (no guest) install completes synchronously.
        let progress =
            if installRing = 0 then Always 2
            else
                match rpcChannelOpt with
                | Some ch -> Wrap(Choose(RingReadable installRing, EndpointReadable ch.Receive), fun _ -> 2)
                | None -> Never
        let mutable progressMethod = 0
        while running do
            let changed =
                model.InstallActive.IsSome &&
                syncUntil (Choose(progress, RawSurface.inputReady surface)) deadlineNever = 2
            let ev =
                if model.InstallActive.IsSome then RawSurface.tryPoll surface
                else RawSurface.pollUntil surface deadlineNever
            let mutable actions : UiAction list = []
            let mutable dirty = false
            let mutable submitSearch = false
            match model.InstallActive, rpcOpt with
            | Some activeId, Some rpc when changed ->
                match CapRpc.invoke rpc progressMethod CapRpc.Empty with
                | CapRpc.Text raw ->
                    let m1, isDone, exitCode = applyInstallProgress model raw
                    model <- m1
                    dirty <- true
                    if isDone then
                        model <- finishInstallProgress model
                        if exitCode = 0 then
                            putS "[APP-STORE] installed "; putS activeId; nl ()
                            model <- markItemInstalled model activeId
                            model <- applyInstallReply model activeId ("installed\t" + activeId)
                            present ()
                            dirty <- false
                        else
                            putS "[APP-STORE] install ERR "; putS activeId; putS " exit="; putd exitCode; nl ()
                            model <- applyRpcError model "store_install" exitCode
                | CapRpc.Error code ->
                    putS "[APP-STORE] install-progress ERR code="; putd code; nl ()
                    model <- finishInstallProgress (applyRpcError model "store_install_progress" code)
                    dirty <- true
                | _ ->
                    model <- finishInstallProgress (applyRpcError model "store_install_progress" CapRpc.badType)
                    dirty <- true
            | _ -> ()
            match ev.Scalar with
            | -1 | 0x06000000 -> running <- false
            | s when (s >>> 24) = 0x02 ->
                let prevHover = model.HoverTarget
                pointerX <- s &&& 0xFFF
                pointerY <- (s >>> 12) &&& 0xFFF
                let m1, a1 = update model (PointerMove(pointerX, pointerY))
                model <- m1
                actions <- a1
                if m1.HoverTarget <> prevHover then dirty <- true
            | BtnLeftDown ->
                submitSearch <- true
                let m1, a1 = update model (Click(pointerX, pointerY))
                model <- m1
                actions <- a1
                dirty <- true
            | BtnLeftUp | FocusOut ->
                let hadPressed = model.PressedTarget.IsSome
                let m1, a1 = update model PointerUp
                model <- m1
                actions <- a1
                if hadPressed then dirty <- true
            | key when key >>> 16 = 0x0101 ->
                let code = key &&& 0xFFFF
                let shift = (ev.Mods &&& 0x22) <> 0
                if code = KeyEsc || code = KeyEnter || code = KeyBackspace || code = KeyUp || code = KeyDown then
                    if code = KeyEnter || code = KeyEsc then submitSearch <- true
                    let m1, a1 = update model (Key(code, shift))
                    model <- m1
                    actions <- a1
                    dirty <- true
                else
                    match evdevToAscii code shift with
                    | Some ch when model.SearchFocused ->
                        let m1, a1 = update model (TypeChar ch)
                        model <- m1
                        actions <- a1
                        dirty <- true
                    | _ -> ()
            | _ -> ()

            for a in actions do
                match a with
                | SearchStore q ->
                    if submitSearch then
                        let searchMsg =
                            if model.RpcConnected then "Searching Flathub for '" + q + "'..."
                            else "Waking System Linux & searching Flathub..."
                        model <- { model with StatusText = searchMsg; StatusOk = true }
                        present ()
                        refreshCatalog q
                        dirty <- true
                | InstallApp appId ->
                    match rpcOpt with
                    | Some rpc ->
                        if model.InstallActive.IsNone then
                            model <- beginInstallProgress model appId
                            present ()
                            if progressMethod = 0 then
                                match CapRpc.lookup rpc "store_install_progress" with
                                | Some methodInfo -> progressMethod <- methodInfo.Id
                                | None -> ()
                            let started =
                                if progressMethod = 0 then CapRpc.Error CapRpc.unknown
                                else CapRpc.byName rpc "store_install_start" (CapRpc.Text appId)
                            match started with
                            | CapRpc.Text _ ->
                                putS "[APP-STORE] install-start "; putS appId; nl ()
                            | CapRpc.Error code ->
                                putS "[APP-STORE] install-start ERR "; putS appId; putS " code="; putd code; nl ()
                                model <- finishInstallProgress (applyRpcError model "store_install_start" code)
                            | _ ->
                                model <- finishInstallProgress { model with StatusText = "store_install_start unexpected reply"; StatusOk = false }
                    | None ->
                        model <- applyRpcDisconnected model "store_install"
                    dirty <- true
                | UninstallApp appId ->
                    match rpcOpt with
                    | Some rpc ->
                        match CapRpc.byName rpc "store_uninstall" (CapRpc.Text appId) with
                        | CapRpc.Text reply ->
                            putS "[APP-STORE] uninstalled "; putS appId; nl ()
                            refreshCatalog model.Query
                            model <- applyUninstallReply model appId reply
                        | CapRpc.Error code ->
                            putS "[APP-STORE] uninstall ERR "; putS appId; putS " code="; putd code; nl ()
                            model <- applyRpcError model "store_uninstall" code
                        | _ ->
                            model <- { model with StatusText = "store_uninstall unexpected reply"; StatusOk = false }
                    | None ->
                        model <- applyRpcDisconnected model "store_uninstall"
                    dirty <- true
                | UpdateAllApps ->
                    match rpcOpt with
                    | Some rpc ->
                        match CapRpc.byName rpc "store_update" (CapRpc.Text "all") with
                        | CapRpc.Text reply ->
                            putS "[APP-STORE] updated "; putS reply; nl ()
                            model <- applyUpdateReply model reply
                        | CapRpc.Error code ->
                            putS "[APP-STORE] update ERR code="; putd code; nl ()
                            model <- applyRpcError model "store_update" code
                        | _ ->
                            model <- { model with StatusText = "store_update unexpected reply"; StatusOk = false }
                    | None ->
                        model <- applyRpcDisconnected model "store_update"
                    dirty <- true
                | OpenApp(appId, origin) ->
                    model <- { model with StatusText = "Launching " + appId + "..."; StatusOk = true }
                    present ()
                    if origin = "Flathub" then
                        match rpcOpt with
                        | Some rpc ->
                            match CapRpc.byName rpc "flatpak_run" (CapRpc.Text appId) with
                            | CapRpc.Text reply ->
                                putS "[APP-STORE] flatpak_run "; putS appId; putS " => "; putS reply; nl ()
                                model <- applyOpenReply model appId reply
                            | CapRpc.Error code ->
                                putS "[APP-STORE] flatpak_run ERR "; putS appId; putS " code="; putd code; nl ()
                                model <- applyRpcError model "flatpak_run" code
                            | _ ->
                                model <- { model with StatusText = "flatpak_run unexpected reply"; StatusOk = false }
                        | None ->
                            putS "[APP-STORE] flatpak_run unavailable "; putS appId; nl ()
                            model <- applyRpcDisconnected model "flatpak_run"
                    else
                        let targetProfile = appManagerProfileFor appId origin
                        if targetProfile.Length > 0 && AppManager.clientAvailable appMgr && AppManager.activate appMgr targetProfile 1 then
                            putS "[APP-STORE] opened "; putS appId; nl ()
                            model <- { model with StatusText = "Launched " + appId; StatusOk = true }
                        else
                            let missing = if targetProfile.Length > 0 then targetProfile else appId
                            putS "[APP-STORE] open unavailable "; putS missing; nl ()
                            model <- { model with StatusText = "Launch unavailable: " + missing; StatusOk = false }
                    dirty <- true

            if dirty then
                present ()

        RawSurface.retire surface
        AppManager.closeClient appMgr
        Option.iter (fun rpc -> CapRpc.release rpc |> ignore) rpcOpt

let start (gpuPort: GpuPort) (winW: int) (winH: int) (env: Env) : ProcIdentity =
    let abort child =
        endpointAbort child
        if env.FontsBuf <> noFrozenBuf then bufFrozenReclaim env.FontsBuf child
    let id =
        spawnWithWiring "app-store" 0 (heapSize 16777216L<bytes>) 524288L<bytes>
            (fun child ->
                let boundGpu = gpuBindPort gpuPort child
                let movedRpc =
                    match env.RpcClient with
                    | None -> Some None
                    | Some ch ->
                        let tx = endpointMoveSend ch.Send child false
                        let rx = endpointMoveRecv ch.Receive child false
                        if int64 tx <> 0L && int64 rx <> 0L then Some (Some { CapRpc.Send = tx; CapRpc.Receive = rx })
                        else None
                let movedAppMgr =
                    if AppManager.clientAvailable env.AppMgr then AppManager.moveClient env.AppMgr child
                    else AppManager.emptyClient
                if not (gpuPortAvailable boundGpu) then None
                elif movedRpc.IsNone then None
                elif env.FontsBuf <> noFrozenBuf && not (bufFrozenShare env.FontsBuf child) then None
                else Some (boundGpu, winW, winH, movedRpc.Value, env.InstallRing, movedAppMgr, env.FontsBuf))
            runStore abort
    if int64 id = 0L then
        gpuClosePort gpuPort
        AppManager.closeClient env.AppMgr
        match env.RpcClient with
        | Some ch ->
            if int64 ch.Send <> 0L then endpointCloseSend ch.Send |> ignore
            if int64 ch.Receive <> 0L then endpointCloseRecv ch.Receive |> ignore
        | None -> ()
        putS "[APP-STORE] FAIL spawn\n"
    id
#endif
