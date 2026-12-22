module AppStoreApp

// ============================================================================
// Modern Dinah/Wisp App Store + Interactive Launched Flatpak Runner
//
// - Pure Model / UiEvent / UiAction / RenderCmd / HitTest core with zero BCL
//   calls and zero module-level mutables. Compiles cleanly under both
//   `dotnet fsi --define:HOST_TEST` and `rbtc --kernel --define ADDR64 --define RBT`.
// - Window size: 860x580 (origin 210, 70).
// - Capability-scoped: talks strictly through injected CapRpc ("LinuxRun/1")
//   and AppManager/1 channels. Zero ambient sockets, files, or globals.
// - Also includes FlatpakRunnerApp: interactive GNOME Calculator (360x440 at
//   520, 140) and generic sandboxed Flatpak window (480x360 at 460, 150).
// ============================================================================

// ============================================================================
// Constants & Modern Slate Palette (0xRRGGBB)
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
let CalcWinW = 360
[<Literal>]
let CalcWinH = 440
[<Literal>]
let CalcOriginX = 520
[<Literal>]
let CalcOriginY = 140

[<Literal>]
let SandboxWinW = 480
[<Literal>]
let SandboxWinH = 360
[<Literal>]
let SandboxOriginX = 460
[<Literal>]
let SandboxOriginY = 150

[<Literal>]
let FilterAll = 0
[<Literal>]
let FilterFlatpak = 1
[<Literal>]
let FilterNative = 2
[<Literal>]
let FilterInstalled = 3

[<Literal>]
let private SidebarW = 172
[<Literal>]
let private HeaderH = 60
[<Literal>]
let private FooterH = 30
[<Literal>]
let private MaxQueryLen = 48
[<Literal>]
let private CardH = 88
[<Literal>]
let private CardGap = 10

// Linux evdev key codes (0x01010000 | code)
[<Literal>]
let KeyEsc = 1
[<Literal>]
let KeyBackspace = 14
[<Literal>]
let KeyEnter = 28

// Modern palette
[<Literal>]
let ColSidebarBg = 0x0F172A      // Dark slate 900
[<Literal>]
let ColSidebarHover = 0x1E293B   // Slate 800
[<Literal>]
let ColSidebarActive = 0x1E293B  // Slate 800
[<Literal>]
let ColSidebarText = 0xCBD5E1    // Slate 300
[<Literal>]
let ColSidebarMuted = 0x64748B   // Slate 500
[<Literal>]
let ColAccent = 0x2563EB         // Blue 600
[<Literal>]
let ColAccentHover = 0x1D4ED8    // Blue 700
[<Literal>]
let ColAccentLight = 0x3B82F6    // Blue 500
[<Literal>]
let ColAccentTint = 0xEFF6FF     // Blue 50
[<Literal>]
let ColCanvasBg = 0xF1F5F9       // Slate 100
[<Literal>]
let ColHeaderBg = 0xFFFFFF       // White
[<Literal>]
let ColCardBg = 0xFFFFFF         // White
[<Literal>]
let ColBorder = 0xE2E8F0         // Slate 200
[<Literal>]
let ColBorderStrong = 0xCBD5E1   // Slate 300
[<Literal>]
let ColInk = 0x0F172A            // Slate 900
[<Literal>]
let ColText = 0x334155           // Slate 700
[<Literal>]
let ColMuted = 0x64748B          // Slate 500
[<Literal>]
let ColWhite = 0xFFFFFF
[<Literal>]
let ColGreen = 0x16A34A          // Green 600
[<Literal>]
let ColGreenHover = 0x15803D     // Green 700
[<Literal>]
let ColGreenBg = 0xDCFCE7        // Green 100
[<Literal>]
let ColGreenFg = 0x166534        // Green 800
[<Literal>]
let ColAmberBg = 0xFEF3C7        // Amber 100
[<Literal>]
let ColAmberFg = 0x92400E        // Amber 800
[<Literal>]
let ColSlatePillBg = 0xE2E8F0    // Slate 200
[<Literal>]
let ColSlatePillFg = 0x334155    // Slate 700
[<Literal>]
let ColDangerBg = 0xFEE2E2       // Red 100
[<Literal>]
let ColDangerBorder = 0xFCA5A5   // Red 300
[<Literal>]
let ColDangerFg = 0xB91C1C       // Red 700
[<Literal>]
let ColCalcDisplay = 0x0F172A    // Slate 900
[<Literal>]
let ColCalcKeyNum = 0xFFFFFF
[<Literal>]
let ColCalcKeyOp = 0xE0E7FF      // Indigo 100
[<Literal>]
let ColCalcKeyOpFg = 0x3730A3    // Indigo 800
[<Literal>]
let ColCalcKeyEq = 0x2563EB      // Blue 600
[<Literal>]
let ColCalcKeyClr = 0xFEE2E2     // Red 100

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
    | HitSearchClear
    | HitUpdateAll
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
    | RoundBox of rect: Rect * fill: int * border: int * borderW: int
    | Text of x: int * y: int * size: int * bold: bool * color: int * text: string

type UiEvent =
    | Click of x: int * y: int
    | PointerMove of x: int * y: int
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
      StatusText: string
      StatusOk: bool
      RpcConnected: bool
      ScrollRow: int }

// ============================================================================
// Pure String & Utility Helpers
// ============================================================================

let private mkRect (x: int) (y: int) (w: int) (h: int) : Rect =
    { X = x; Y = y; W = (if w < 0 then 0 else w); H = (if h < 0 then 0 else h) }

let private pointInRect (r: Rect) (x: int) (y: int) : bool =
    x >= r.X && x < r.X + r.W && y >= r.Y && y < r.Y + r.H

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

let private iconColorFor (appId: string) (origin: string) : int =
    if appId = "org.gnome.Calculator" then 0x2563EB
    elif appId = "org.gimp.GIMP" then 0x7C3AED
    elif appId = "org.mozilla.firefox" then 0xEA580C
    elif appId = "org.videolan.VLC" then 0xD97706
    elif appId = "org.libreoffice.LibreOffice" then 0x0D9488
    elif appId = "md.obsidian.Obsidian" then 0x6D28D9
    elif appId = "com.visualstudio.code" then 0x0284C7
    elif appId = "org.gnome.TextEditor" then 0x475569
    elif origin = "Packages/1" then 0x0F766E
    else 0x334155

let private indexOfSpace (s: string) : int =
    let mutable found = -1
    let mutable i = 0
    while found < 0 && i < s.Length do
        if s.[i] = ' ' then found <- i
        i <- i + 1
    found

let private monogramFor (name: string) : string =
    if name.Length = 0 then "?"
    elif name.Length = 1 then name
    else
        let sp = indexOfSpace name
        if sp > 0 && sp + 1 < name.Length then
            name.Substring(0, 1) + name.Substring(sp + 1, 1)
        else
            name.Substring(0, 2)

let private capPillColors (cap: string) : int * int =
    if cap = "No Net" || cap = "No Ambient FS" then ColGreenBg, ColGreenFg
    elif cap = "Net" || cap = "Audio" then ColAmberBg, ColAmberFg
    elif containsSubstr cap "Portal:" || cap = "Scoped Storage" then ColAccentTint, ColAccent
    else ColSlatePillBg, ColSlatePillFg

let private isAllowedQueryChar (c: char) : bool =
    let code = int c
    (code >= 65 && code <= 90)
    || (code >= 97 && code <= 122)
    || (code >= 48 && code <= 57)
    || code = 45 || code = 46 || code = 95 || code = 32

// ============================================================================
// Default Fallback Catalog & LinuxRun/1 Catalog Parser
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
       { AppId = "rbt.os.LinuxMgr"
         Name = "Linux Mgr"
         Origin = "Packages/1"
         Category = "System"
         Summary = "Manage Linux compartments, Nix closures, and Flatpaks"
         Version = "1.0.0"
         SizeMb = 4
         Capabilities = [| "Display"; "LinuxRun/1"; "No Ambient FS" |]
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
        elif appId = "rbt.os.LinuxMgr" then "linux-mgr"
        else "app-store"
    else
        "flatpak:" + appId

let initialModel (w: int) (h: int) : Model =
    { WinW = (if w < 480 then 480 else w)
      WinH = (if h < 360 then 360 else h)
      Items = defaultItems ()
      Filter = FilterAll
      Query = ""
      SearchFocused = false
      HoverTarget = None
      StatusText = "Flathub + Packages/1 catalog ready"
      StatusOk = true
      RpcConnected = false
      ScrollRow = 0 }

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
    let out = Array.init items.Length (fun i ->
        let it = items.[i]
        if it.AppId = appId then { it with Installed = installed } else it)
    out

let private findItem (items: StoreItem[]) (appId: string) : StoreItem option =
    let mutable found = None
    let mutable i = 0
    while found.IsNone && i < items.Length do
        if items.[i].AppId = appId then found <- Some items.[i]
        i <- i + 1
    found

// ============================================================================
// Pure Layout & Render Command Generation (Modern Slate + Crisp White Cards)
// ============================================================================

let layoutAndRender (m: Model) : HitBox list * RenderCmd list =
    let w = m.WinW
    let h = m.WinH
    let mutable hits : HitBox list = []
    let mutable cmds : RenderCmd list = []

    cmds <- Clear ColCanvasBg :: cmds

    // Left dark slate sidebar
    cmds <- FillRect(mkRect 0 0 SidebarW h, ColSidebarBg) :: cmds
    cmds <- FillRect(mkRect (SidebarW - 1) 0 1 h, 0x1E293B) :: cmds

    // Brand mark
    cmds <- RoundBox(mkRect 16 14 32 32, ColAccent, ColAccentLight, 1) :: cmds
    cmds <- Text(25, 35, 13, true, ColWhite, "RS") :: cmds
    cmds <- Text(56, 28, 13, true, ColWhite, "App Store") :: cmds
    cmds <- Text(56, 43, 9, false, ColSidebarMuted, "Flathub + rbt-os") :: cmds

    // Sidebar section title
    cmds <- Text(16, 78, 9, true, ColSidebarMuted, "DISCOVER") :: cmds

    let navItems =
        [| (FilterAll, "All Apps", m.Items.Length)
           (FilterFlatpak, "Flatpak", (let mutable c = 0 in (for i = 0 to m.Items.Length - 1 do if m.Items.[i].Origin = "Flathub" then c <- c + 1); c))
           (FilterNative, "Native", (let mutable c = 0 in (for i = 0 to m.Items.Length - 1 do if m.Items.[i].Origin = "Packages/1" then c <- c + 1); c))
           (FilterInstalled, "Installed", (let mutable c = 0 in (for i = 0 to m.Items.Length - 1 do if m.Items.[i].Installed then c <- c + 1); c)) |]

    for ni = 0 to navItems.Length - 1 do
        let (fid, label, cnt) = navItems.[ni]
        let ny = 90 + ni * 38
        let nr = mkRect 10 ny (SidebarW - 20) 32
        let isActive = m.Filter = fid
        let isHover = m.HoverTarget = Some (HitFilter fid)
        if isActive then
            cmds <- RoundBox(nr, ColSidebarActive, ColAccentLight, 1) :: cmds
            cmds <- FillRect(mkRect 10 (ny + 6) 3 20, ColAccentLight) :: cmds
        elif isHover then
            cmds <- RoundBox(nr, ColSidebarHover, ColSidebarHover, 0) :: cmds
        let fg = if isActive then ColWhite else ColSidebarText
        cmds <- Text(24, ny + 21, 11, isActive, fg, label) :: cmds
        let badgeTxt = intToStr cnt
        let badgeR = mkRect (SidebarW - 44) (ny + 8) 26 16
        cmds <- RoundBox(badgeR, (if isActive then ColAccent else 0x1E293B), (if isActive then ColAccent else 0x334155), 1) :: cmds
        cmds <- Text(badgeR.X + (if cnt >= 10 then 6 else 9), badgeR.Y + 12, 9, true, ColWhite, badgeTxt) :: cmds
        hits <- { Target = HitFilter fid; Rect = nr; Label = label } :: hits

    // Sandbox info panel at bottom of sidebar
    let infoR = mkRect 12 (h - FooterH - 86) (SidebarW - 24) 74
    cmds <- RoundBox(infoR, 0x1E293B, 0x334155, 1) :: cmds
    cmds <- Text(infoR.X + 10, infoR.Y + 20, 9, true, ColAccentLight, "SANDBOX ISOLATION") :: cmds
    cmds <- Text(infoR.X + 10, infoR.Y + 36, 9, false, ColSidebarText, "Co-kernel Flatpak") :: cmds
    cmds <- Text(infoR.X + 10, infoR.Y + 50, 9, false, ColSidebarMuted, "No ambient FS") :: cmds
    cmds <- Text(infoR.X + 10, infoR.Y + 63, 9, false, ColSidebarMuted, "Signed Packages/1") :: cmds

    // Main area header
    let mainX = SidebarW
    let mainW = w - SidebarW
    cmds <- FillRect(mkRect mainX 0 mainW HeaderH, ColHeaderBg) :: cmds
    cmds <- FillRect(mkRect mainX (HeaderH - 1) mainW 1, ColBorder) :: cmds

    // Search bar
    let searchX = mainX + 18
    let searchY = 13
    let updW = 92
    let searchW = mainW - 18 - 18 - updW - 12
    let searchH = 34
    let searchR = mkRect searchX searchY searchW searchH
    let sBorder = if m.SearchFocused then ColAccent else ColBorderStrong
    let sBorderW = if m.SearchFocused then 2 else 1
    cmds <- RoundBox(searchR, ColWhite, sBorder, sBorderW) :: cmds
    if m.Query.Length = 0 then
        let placeholder = if m.SearchFocused then "Type to search Flathub & Packages/1..." else "Search apps (e.g. calc, gimp, notes)..."
        cmds <- Text(searchX + 14, searchY + 21, 11, false, ColMuted, placeholder) :: cmds
    else
        let shown = m.Query + (if m.SearchFocused then "|" else "")
        cmds <- Text(searchX + 14, searchY + 21, 11, false, ColInk, truncateText shown 52) :: cmds
    hits <- { Target = HitSearchBox; Rect = searchR; Label = "search" } :: hits

    // Search clear button (always hit-mapped at right edge of search box for deterministic coords)
    let clearR = mkRect (searchX + searchW - 28) (searchY + 6) 22 22
    if m.Query.Length > 0 then
        cmds <- RoundBox(clearR, ColSlatePillBg, ColBorderStrong, 1) :: cmds
        cmds <- Text(clearR.X + 7, clearR.Y + 15, 11, true, ColText, "x") :: cmds
    hits <- { Target = HitSearchClear; Rect = clearR; Label = "clear" } :: hits

    // Update All button
    let updR = mkRect (searchX + searchW + 12) searchY updW searchH
    let updBg = if m.HoverTarget = Some HitUpdateAll then ColSlatePillBg else ColHeaderBg
    cmds <- RoundBox(updR, updBg, ColBorderStrong, 1) :: cmds
    cmds <- Text(updR.X + 14, updR.Y + 21, 11, true, ColText, "Update All") :: cmds
    hits <- { Target = HitUpdateAll; Rect = updR; Label = "update_all" } :: hits

    // Main list header strip
    let visible = filteredItems m
    let listTitle =
        if m.Filter = FilterFlatpak then "Flatpak Apps (Flathub)"
        elif m.Filter = FilterNative then "Native rbt-os Apps (Packages/1)"
        elif m.Filter = FilterInstalled then "Installed Applications"
        else "All Applications"
    cmds <- Text(mainX + 18, HeaderH + 22, 12, true, ColInk, listTitle) :: cmds
    cmds <- Text(mainX + mainW - 92, HeaderH + 22, 10, false, ColMuted, intToStr visible.Length + " shown") :: cmds

    // App cards
    let cardsTopY = HeaderH + 34
    let cardsBottomY = h - FooterH - 8
    let cardX = mainX + 18
    let cardW = mainW - 36
    let mutable cy = cardsTopY
    let startIdx = if m.ScrollRow < 0 then 0 else m.ScrollRow

    if visible.Length = 0 then
        let emptyR = mkRect cardX cy cardW 84
        cmds <- RoundBox(emptyR, ColCardBg, ColBorder, 1) :: cmds
        cmds <- Text(cardX + 24, cy + 38, 12, true, ColInk, "No matching applications") :: cmds
        cmds <- Text(cardX + 24, cy + 58, 10, false, ColMuted, "Try clearing the search query or switching filter tabs.") :: cmds
    else
        let mutable i = startIdx
        while i < visible.Length && cy + CardH <= cardsBottomY do
            let it = visible.[i]
            let cr = mkRect cardX cy cardW CardH
            cmds <- RoundBox(cr, ColCardBg, ColBorder, 1) :: cmds

            // Icon monogram tile
            let iconR = mkRect (cardX + 14) (cy + 20) 48 48
            cmds <- RoundBox(iconR, iconColorFor it.AppId it.Origin, iconColorFor it.AppId it.Origin, 0) :: cmds
            cmds <- Text(iconR.X + 13, iconR.Y + 30, 15, true, ColWhite, monogramFor it.Name) :: cmds

            // Title + Origin badge + Version/Size
            let tx = cardX + 74
            cmds <- Text(tx, cy + 25, 13, true, ColInk, truncateText it.Name 28) :: cmds
            let originX = tx + min 190 (it.Name.Length * 7 + 18)
            let isFlatpak = it.Origin = "Flathub"
            let origW = if isFlatpak then 58 else 72
            let origR = mkRect originX (cy + 12) origW 16
            cmds <- RoundBox(origR, (if isFlatpak then ColAccentTint else ColGreenBg), (if isFlatpak then 0xBFDBFE else 0x86EFAC), 1) :: cmds
            cmds <- Text(origR.X + 7, origR.Y + 12, 9, true, (if isFlatpak then ColAccent else ColGreenFg), it.Origin) :: cmds
            if it.Installed then
                let instR = mkRect (originX + origW + 6) (cy + 12) 56 16
                cmds <- RoundBox(instR, ColGreenBg, 0x86EFAC, 1) :: cmds
                cmds <- Text(instR.X + 7, instR.Y + 12, 9, true, ColGreenFg, "Installed") :: cmds

            // Summary line
            cmds <- Text(tx, cy + 44, 10, false, ColText, truncateText it.Summary 56) :: cmds

            // Capability pills + metadata
            let mutable px = tx
            let py = cy + 56
            let maxPillX = cardX + cardW - 186
            for ci = 0 to it.Capabilities.Length - 1 do
                let cap = it.Capabilities.[ci]
                let pw = cap.Length * 6 + 14
                if px + pw <= maxPillX then
                    let pBg, pFg = capPillColors cap
                    cmds <- RoundBox(mkRect px py pw 18, pBg, pBg, 0) :: cmds
                    cmds <- Text(px + 7, py + 13, 9, true, pFg, cap) :: cmds
                    px <- px + pw + 6
            let metaTxt = "v" + it.Version + " · " + intToStr it.SizeMb + " MB"
            if px + 84 <= maxPillX + 12 then
                cmds <- Text(px + 4, py + 13, 9, false, ColMuted, metaTxt) :: cmds

            // Right-side action button(s)
            if not it.Installed then
                let btnR = mkRect (cardX + cardW - 110) (cy + 27) 94 34
                let bg = if m.HoverTarget = Some (HitInstall it.AppId) then ColAccentHover else ColAccent
                cmds <- RoundBox(btnR, bg, bg, 0) :: cmds
                cmds <- Text(btnR.X + 27, btnR.Y + 21, 11, true, ColWhite, "Install") :: cmds
                hits <- { Target = HitInstall it.AppId; Rect = btnR; Label = "install:" + it.AppId } :: hits
            else
                let openR = mkRect (cardX + cardW - 102) (cy + 27) 86 34
                let openBg = if m.HoverTarget = Some (HitOpen it.AppId) then ColGreenHover else ColGreen
                cmds <- RoundBox(openR, openBg, openBg, 0) :: cmds
                cmds <- Text(openR.X + 26, openR.Y + 21, 11, true, ColWhite, "Open") :: cmds
                hits <- { Target = HitOpen it.AppId; Rect = openR; Label = "open:" + it.AppId } :: hits
                if isFlatpak then
                    let unR = mkRect (cardX + cardW - 178) (cy + 27) 68 34
                    let unBg = if m.HoverTarget = Some (HitUninstall it.AppId) then ColDangerBg else ColWhite
                    cmds <- RoundBox(unR, unBg, ColDangerBorder, 1) :: cmds
                    cmds <- Text(unR.X + 9, unR.Y + 21, 10, true, ColDangerFg, "Remove") :: cmds
                    hits <- { Target = HitUninstall it.AppId; Rect = unR; Label = "uninstall:" + it.AppId } :: hits

            cy <- cy + CardH + CardGap
            i <- i + 1

    // Footer status bar
    let fy = h - FooterH
    cmds <- FillRect(mkRect mainX fy mainW FooterH, ColHeaderBg) :: cmds
    cmds <- FillRect(mkRect mainX fy mainW 1, ColBorder) :: cmds
    let dotCol = if m.StatusOk then ColGreen else ColDangerFg
    cmds <- RoundBox(mkRect (mainX + 16) (fy + 11) 8 8, dotCol, dotCol, 0) :: cmds
    cmds <- Text(mainX + 30, fy + 19, 10, false, ColText, truncateText m.StatusText 64) :: cmds
    let rpcLabel = if m.RpcConnected then "LinuxRun/1 live" else "Local catalog"
    cmds <- Text(mainX + mainW - 104, fy + 19, 10, true, (if m.RpcConnected then ColGreenFg else ColMuted), rpcLabel) :: cmds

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
    | HitSearchClear ->
        { m with Query = ""; ScrollRow = 0; SearchFocused = true; StatusText = "Search cleared"; StatusOk = true },
        [ SearchStore "" ]
    | HitUpdateAll ->
        { m with StatusText = "Checking Flatpak updates..."; StatusOk = true },
        [ UpdateAllApps ]
    | HitInstall appId ->
        let nextItems = setItemInstalled m.Items appId true
        let name = match findItem m.Items appId with Some it -> it.Name | None -> appId
        { m with Items = nextItems; StatusText = "Installed " + name; StatusOk = true },
        [ InstallApp appId ]
    | HitUninstall appId ->
        let nextItems = setItemInstalled m.Items appId false
        let name = match findItem m.Items appId with Some it -> it.Name | None -> appId
        { m with Items = nextItems; StatusText = "Removed " + name; StatusOk = true },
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
        | None -> { m with SearchFocused = false }, []
        | Some hb ->
            let m0 =
                match hb.Target with
                | HitSearchBox | HitSearchClear -> m
                | _ -> { m with SearchFocused = false }
            applyTarget m0 hb.Target
    | PointerMove(x, y) ->
        let hv =
            match hitTest m x y with
            | Some hb -> Some hb.Target
            | None -> None
        if hv = m.HoverTarget then m, []
        else { m with HoverTarget = hv }, []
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
// Pure Interactive GNOME Calculator Model (launched via FlatpakRunnerApp)
// ============================================================================

type CalcModel =
    { WinW: int
      WinH: int
      Display: string
      Acc: int64
      PendingOp: string     // "" | "+" | "-" | "*" | "/"
      FreshInput: bool
      HasError: bool
      HoverKey: string }

type CalcHit =
    { Key: string
      Rect: Rect }

let calcInitialModel () : CalcModel =
    { WinW = CalcWinW
      WinH = CalcWinH
      Display = "0"
      Acc = 0L
      PendingOp = ""
      FreshInput = true
      HasError = false
      HoverKey = "" }

let private int64ToStr (v: int64) : string =
    if v = 0L then "0"
    else
        let neg = v < 0L
        let mutable n = if neg then -v else v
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

let private parseDisplayInt64 (s: string) : int64 =
    let mutable v = 0L
    let mutable neg = false
    let mutable i = 0
    if s.Length > 0 && s.[0] = '-' then
        neg <- true
        i <- 1
    while i < s.Length do
        let c = int s.[i]
        if c >= 48 && c <= 57 then
            v <- v * 10L + int64 (c - 48)
        i <- i + 1
    if neg then -v else v

let private applyCalcOp (op: string) (a: int64) (b: int64) : int64 * bool =
    if op = "+" then a + b, false
    elif op = "-" then a - b, false
    elif op = "*" then a * b, false
    elif op = "/" then
        if b = 0L then 0L, true
        else a / b, false
    else b, false

let calcPress (m: CalcModel) (key: string) : CalcModel =
    if key = "C" then
        { m with Display = "0"; Acc = 0L; PendingOp = ""; FreshInput = true; HasError = false }
    elif m.HasError then
        if key.Length = 1 && key.[0] >= '0' && key.[0] <= '9' then
            { m with Display = key; Acc = 0L; PendingOp = ""; FreshInput = false; HasError = false }
        else m
    elif key.Length = 1 && key.[0] >= '0' && key.[0] <= '9' then
        let next =
            if m.FreshInput || m.Display = "0" then key
            elif m.Display.Length >= 12 then m.Display
            else m.Display + key
        { m with Display = next; FreshInput = false }
    elif key = "+" || key = "-" || key = "*" || key = "/" then
        let cur = parseDisplayInt64 m.Display
        if m.PendingOp.Length > 0 && not m.FreshInput then
            let res, err = applyCalcOp m.PendingOp m.Acc cur
            if err then { m with Display = "Err"; HasError = true; PendingOp = ""; FreshInput = true }
            else { m with Display = int64ToStr res; Acc = res; PendingOp = key; FreshInput = true }
        else
            { m with Acc = cur; PendingOp = key; FreshInput = true }
    elif key = "=" then
        if m.PendingOp.Length = 0 then m
        else
            let cur = parseDisplayInt64 m.Display
            let res, err = applyCalcOp m.PendingOp m.Acc cur
            if err then { m with Display = "Err"; HasError = true; PendingOp = ""; FreshInput = true }
            else { m with Display = int64ToStr res; Acc = res; PendingOp = ""; FreshInput = true }
    else m

let calcLayoutAndRender (m: CalcModel) : CalcHit list * RenderCmd list =
    let w = m.WinW
    let h = m.WinH
    let mutable hits : CalcHit list = []
    let mutable cmds : RenderCmd list = []

    cmds <- Clear ColCanvasBg :: cmds

    // Flatpak capability badge header
    cmds <- FillRect(mkRect 0 0 w 52, ColSidebarBg) :: cmds
    cmds <- Text(14, 21, 11, true, ColWhite, "GNOME Calculator") :: cmds
    cmds <- Text(14, 38, 9, false, ColSidebarText, "Flatpak · org.gnome.Calculator") :: cmds
    cmds <- RoundBox(mkRect (w - 134) 10 50 16, ColGreenBg, 0x86EFAC, 1) :: cmds
    cmds <- Text(w - 127, 22, 9, true, ColGreenFg, "No Net") :: cmds
    cmds <- RoundBox(mkRect (w - 78) 10 66 16, ColGreenBg, 0x86EFAC, 1) :: cmds
    cmds <- Text(w - 71, 22, 9, true, ColGreenFg, "No Amb FS") :: cmds

    // Display readout
    let dispR = mkRect 14 66 (w - 28) 76
    cmds <- RoundBox(dispR, ColCalcDisplay, 0x334155, 1) :: cmds
    if m.PendingOp.Length > 0 then
        cmds <- Text(dispR.X + 14, dispR.Y + 24, 11, false, ColSidebarMuted, int64ToStr m.Acc + " " + m.PendingOp) :: cmds
    let dW = m.Display.Length * 19
    let dx = max (dispR.X + 14) (dispR.X + dispR.W - 18 - dW)
    cmds <- Text(dx, dispR.Y + 56, 30, true, ColWhite, m.Display) :: cmds

    // 4x4 Button grid
    let keys =
        [| "7"; "8"; "9"; "/"
           "4"; "5"; "6"; "*"
           "1"; "2"; "3"; "-"
           "C"; "0"; "="; "+" |]
    let gap = 10
    let gridX = 14
    let gridY = 158
    let btnW = (w - 28 - gap * 3) / 4
    let btnH = (h - gridY - 18 - gap * 3) / 4
    for r = 0 to 3 do
        for c = 0 to 3 do
            let k = keys.[r * 4 + c]
            let bx = gridX + c * (btnW + gap)
            let by = gridY + r * (btnH + gap)
            let br = mkRect bx by btnW btnH
            let bg, fg, bdr =
                if k = "=" then ColCalcKeyEq, ColWhite, ColAccentHover
                elif k = "C" then ColCalcKeyClr, ColDangerFg, ColDangerBorder
                elif k = "+" || k = "-" || k = "*" || k = "/" then ColCalcKeyOp, ColCalcKeyOpFg, 0xC7D2FE
                else ColCalcKeyNum, ColInk, ColBorderStrong
            let effBg = if m.HoverKey = k && k <> "=" then ColSlatePillBg else bg
            cmds <- RoundBox(br, effBg, bdr, 1) :: cmds
            cmds <- Text(bx + btnW / 2 - 6, by + btnH / 2 + 7, 18, true, fg, k) :: cmds
            hits <- { Key = k; Rect = br } :: hits

    List.rev hits, List.rev cmds

let calcHitTest (m: CalcModel) (x: int) (y: int) : string option =
    let hits, _ = calcLayoutAndRender m
    let mutable found = None
    for h in hits do
        if pointInRect h.Rect x y then found <- Some h.Key
    found

let calcKeyRect (m: CalcModel) (key: string) : Rect option =
    let hits, _ = calcLayoutAndRender m
    let mutable found = None
    for h in hits do
        if found.IsNone && h.Key = key then found <- Some h.Rect
    found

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
      AppMgr: AppManager.Client
      FontsBuf: FrozenBuf }

[<Literal>]
let private BtnLeftDown = 0x03010110
[<Literal>]
let private BtnLeftUp = 0x03000110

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
        | RenderCmd.RoundBox(r, fill, border, borderW) ->
            if r.W > 0 && r.H > 0 then
                if borderW > 0 && r.W > borderW * 2 && r.H > borderW * 2 then
                    out <- rectCmd r border :: out
                    out <- rectCmd (mkRect (r.X + borderW) (r.Y + borderW) (r.W - borderW * 2) (r.H - borderW * 2)) fill :: out
                else
                    out <- rectCmd r fill :: out
        | RenderCmd.Text(x, y, size, bold, hex, txt) ->
            if txt.Length > 0 then
                let fonts = if bold then boldFonts else regFonts
                let runs = Text.layoutWithFallback fonts (float size) txt
                out <- Cmd.DrawGlyphs(vec2 (float x) (float y), runs, Solid(toColor hex)) :: out
    List.rev out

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

let private loadUiFonts (fontsBuf: FrozenBuf) : Text.FontData list * Text.FontData list =
    let notoReg = NotoSans.regular ()
    let notoBold = NotoSans.bold ()
    if fontsBuf = noFrozenBuf || not (bufFrozenTake fontsBuf) then
        [ notoReg; notoBold ], [ notoBold; notoReg ]
    else
        let regOut, boldOut =
            match readFrozenBytes fontsBuf with
            | None -> [ notoReg; notoBold ], [ notoBold; notoReg ]
            | Some bytes ->
                let registry = WebFont.create ()
                let h = WebFont.register registry bytes
                match (if h >= 3 then WebFont.scalableFace registry h else None) with
                | Some f -> [ f; notoReg ], [ f; notoBold ]
                | None -> [ notoReg; notoBold ], [ notoBold; notoReg ]
        bufFrozenRelease fontsBuf
        regOut, boldOut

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

let private runStore (gpuPort: GpuPort, winW: int, winH: int, rpcChannelOpt: CapRpc.Channel option, appMgr: AppManager.Client, fontsBuf: FrozenBuf) =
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
        let mutable model = initialModel safeW safeH
        let refreshCatalog (query: string) =
            match rpcOpt with
            | Some rpc ->
                match CapRpc.byName rpc "store_search" (CapRpc.Text query) with
                | CapRpc.Text raw ->
                    let parsed = parseCatalogResponse raw
                    model <- { model with Items = parsed; RpcConnected = true }
                    putS "[APP-STORE] search="; putS query; putS " count="; putd parsed.Length; nl ()
                | CapRpc.Error code ->
                    putS "[APP-STORE] store_search err="; putd code; nl ()
                    model <- { model with StatusText = "Search error " + intToStr code; StatusOk = false }
                | _ -> ()
            | None ->
                putS "[APP-STORE] search="; putS query; putS " count="; putd (filteredItems model).Length; nl ()

        refreshCatalog ""

        let present () =
            let _, cmds = layoutAndRender model
            let rcmds = toRendererCmds regFonts boldFonts cmds
            raster.Init safeW safeH
            raster.Submit rcmds
            let frame = raster.Finish ()
            RawSurface.presentWith surface (fun h _len ->
                let dst = bufAddrPtr h
                if kIsNull dst then false
                else
                    let px = frame.Px
                    let count = min (safeW * safeH) px.Length
                    for i = 0 to count - 1 do
                        kWr32 dst (i * 4<bytes>) (int px.[i])
                    true) |> ignore

        present ()
        putS "[APP-STORE] ready"
        putRect "search" (searchBoxRect model)
        putRect "card0_btn" (card0ActionRect model)
        nl ()

        let mutable pointerX = 0
        let mutable pointerY = 0
        let mutable running = true
        while running do
            let ev = RawSurface.poll surface
            let mutable actions : UiAction list = []
            let mutable dirty = false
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
                let m1, a1 = update model (Click(pointerX, pointerY))
                model <- m1
                actions <- a1
                dirty <- true
            | key when key >>> 16 = 0x0101 ->
                let code = key &&& 0xFFFF
                let shift = (ev.Mods &&& 0x22) <> 0
                if code = KeyEsc || code = KeyEnter || code = KeyBackspace then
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
                    refreshCatalog q
                    dirty <- true
                | InstallApp appId ->
                    match rpcOpt with
                    | Some rpc ->
                        match CapRpc.byName rpc "store_install" (CapRpc.Text appId) with
                        | CapRpc.Text _ ->
                            putS "[APP-STORE] installed "; putS appId; nl ()
                            refreshCatalog model.Query
                            model <- { model with StatusText = "Installed " + appId; StatusOk = true }
                        | CapRpc.Error code ->
                            putS "[APP-STORE] install ERR "; putS appId; putS " code="; putd code; nl ()
                            model <- { model with StatusText = "Install failed (" + intToStr code + ")"; StatusOk = false }
                        | _ -> ()
                    | None ->
                        putS "[APP-STORE] installed "; putS appId; nl ()
                    dirty <- true
                | UninstallApp appId ->
                    match rpcOpt with
                    | Some rpc ->
                        match CapRpc.byName rpc "store_uninstall" (CapRpc.Text appId) with
                        | CapRpc.Text _ ->
                            putS "[APP-STORE] uninstalled "; putS appId; nl ()
                            refreshCatalog model.Query
                            model <- { model with StatusText = "Removed " + appId; StatusOk = true }
                        | CapRpc.Error code ->
                            model <- { model with StatusText = "Uninstall failed (" + intToStr code + ")"; StatusOk = false }
                        | _ -> ()
                    | None ->
                        putS "[APP-STORE] uninstalled "; putS appId; nl ()
                    dirty <- true
                | UpdateAllApps ->
                    match rpcOpt with
                    | Some rpc ->
                        match CapRpc.byName rpc "store_update" (CapRpc.Text "all") with
                        | CapRpc.Text msg ->
                            putS "[APP-STORE] updated "; putS msg; nl ()
                            model <- { model with StatusText = "All Flatpak apps up to date"; StatusOk = true }
                        | CapRpc.Error code ->
                            model <- { model with StatusText = "Update failed (" + intToStr code + ")"; StatusOk = false }
                        | _ -> ()
                    | None -> ()
                    dirty <- true
                | OpenApp(appId, origin) ->
                    if origin = "Flathub" then
                        match rpcOpt with
                        | Some rpc ->
                            CapRpc.byName rpc "flatpak_run" (CapRpc.Text appId) |> ignore
                        | None -> ()
                    let targetProfile = appManagerProfileFor appId origin
                    if AppManager.clientAvailable appMgr && AppManager.activate appMgr targetProfile 1 then
                        putS "[APP-STORE] opened "; putS appId; nl ()
                        model <- { model with StatusText = "Launched " + appId; StatusOk = true }
                    else
                        putS "[APP-STORE] open unavailable "; putS targetProfile; nl ()
                        model <- { model with StatusText = "Launch unavailable: " + targetProfile; StatusOk = false }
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
                else Some (boundGpu, winW, winH, movedRpc.Value, movedAppMgr, env.FontsBuf))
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

// ============================================================================
// Interactive Flatpak Runner Window (Calculator + generic sandbox apps)
// ============================================================================

let private runCalculator (gpuPort: GpuPort, winW: int, winH: int, fontsBuf: FrozenBuf) =
    bufCapStrict ()
    let safeW = max 280 winW
    let safeH = max 340 winH
    let (regFonts, boldFonts) = loadUiFonts fontsBuf
    match RawSurface.openClient gpuPort safeW safeH with
    | None -> putS "[CALC] FAIL window open\n"
    | Some surface ->
        let raster = Raster.create ()
        let mutable model = { calcInitialModel () with WinW = safeW; WinH = safeH }
        let present () =
            let _, cmds = calcLayoutAndRender model
            let rcmds = toRendererCmds regFonts boldFonts cmds
            raster.Init safeW safeH
            raster.Submit rcmds
            let frame = raster.Finish ()
            RawSurface.presentWith surface (fun h _len ->
                let dst = bufAddrPtr h
                if kIsNull dst then false
                else
                    let px = frame.Px
                    let count = min (safeW * safeH) px.Length
                    for i = 0 to count - 1 do
                        kWr32 dst (i * 4<bytes>) (int px.[i])
                    true) |> ignore

        present ()
        putS "[CALC] ready"
        putRect "btn7" (calcKeyRect model "7")
        putRect "btn_add" (calcKeyRect model "+")
        putRect "btn5" (calcKeyRect model "5")
        putRect "btn_eq" (calcKeyRect model "=")
        putRect "btn_c" (calcKeyRect model "C")
        nl ()

        let mutable pointerX = 0
        let mutable pointerY = 0
        let mutable running = true
        while running do
            let ev = RawSurface.poll surface
            let mutable dirty = false
            match ev.Scalar with
            | -1 | 0x06000000 -> running <- false
            | s when (s >>> 24) = 0x02 ->
                pointerX <- s &&& 0xFFF
                pointerY <- (s >>> 12) &&& 0xFFF
                let hk = match calcHitTest model pointerX pointerY with Some k -> k | None -> ""
                if hk <> model.HoverKey then
                    model <- { model with HoverKey = hk }
                    dirty <- true
            | BtnLeftDown ->
                match calcHitTest model pointerX pointerY with
                | Some k ->
                    model <- calcPress model k
                    putS "[CALC] display="; putS model.Display; nl ()
                    dirty <- true
                | None -> ()
            | key when key >>> 16 = 0x0101 ->
                let code = key &&& 0xFFFF
                let shift = (ev.Mods &&& 0x22) <> 0
                if code = 28 then
                    model <- calcPress model "="
                    putS "[CALC] display="; putS model.Display; nl ()
                    dirty <- true
                elif code = 1 || code = 46 then
                    model <- calcPress model "C"
                    putS "[CALC] display="; putS model.Display; nl ()
                    dirty <- true
                elif code = 13 && shift then
                    model <- calcPress model "+"
                    dirty <- true
                elif code = 12 then
                    model <- calcPress model "-"
                    dirty <- true
                elif code = 9 && shift then
                    model <- calcPress model "*"
                    dirty <- true
                elif code = 53 then
                    model <- calcPress model "/"
                    dirty <- true
                elif code >= 2 && code <= 11 then
                    let digit = if code = 11 then "0" else intToStr (code - 1)
                    model <- calcPress model digit
                    putS "[CALC] display="; putS model.Display; nl ()
                    dirty <- true
            | _ -> ()
            if dirty then present ()
        RawSurface.retire surface

let private runGenericFlatpak (gpuPort: GpuPort, winW: int, winH: int, appId: string, fontsBuf: FrozenBuf) =
    bufCapStrict ()
    let safeW = max 320 winW
    let safeH = max 240 winH
    let (regFonts, boldFonts) = loadUiFonts fontsBuf
    match RawSurface.openClient gpuPort safeW safeH with
    | None -> putS "[FLATPAK] FAIL window open\n"
    | Some surface ->
        let raster = Raster.create ()
        let itemOpt = findItem (defaultItems ()) appId
        let appName = match itemOpt with Some it -> it.Name | None -> appId
        let version = match itemOpt with Some it -> it.Version | None -> "latest"
        let caps = match itemOpt with Some it -> it.Capabilities | None -> [| "Display"; "No Net"; "No Ambient FS" |]
        let mutable pingCount = 0
        let present () =
            let mutable cmds : RenderCmd list = []
            cmds <- RenderCmd.Clear ColCanvasBg :: cmds
            cmds <- RenderCmd.FillRect(mkRect 0 0 safeW 56, ColSidebarBg) :: cmds
            cmds <- RenderCmd.Text(18, 25, 14, true, ColWhite, appName) :: cmds
            cmds <- RenderCmd.Text(18, 43, 10, false, ColSidebarText, "Flatpak · " + appId + " · v" + version) :: cmds
            let cardR = mkRect 18 74 (safeW - 36) (safeH - 134)
            cmds <- RenderCmd.RoundBox(cardR, ColWhite, ColBorder, 1) :: cmds
            cmds <- RenderCmd.Text(cardR.X + 18, cardR.Y + 28, 12, true, ColInk, "Sandboxed Flatpak Session") :: cmds
            cmds <- RenderCmd.Text(cardR.X + 18, cardR.Y + 50, 10, false, ColText, "Profile: default   ·   Co-kernel isolation active") :: cmds
            let mutable px = cardR.X + 18
            let py = cardR.Y + 68
            for ci = 0 to caps.Length - 1 do
                let cap = caps.[ci]
                let pw = cap.Length * 6 + 14
                let pBg, pFg = capPillColors cap
                cmds <- RenderCmd.RoundBox(mkRect px py pw 20, pBg, pBg, 0) :: cmds
                cmds <- RenderCmd.Text(px + 7, py + 14, 9, true, pFg, cap) :: cmds
                px <- px + pw + 8
            cmds <- RenderCmd.Text(cardR.X + 18, cardR.Y + 118, 10, false, ColMuted, "Sandbox heartbeats: " + intToStr pingCount) :: cmds
            let btnR = mkRect 18 (safeH - 46) 136 32
            cmds <- RenderCmd.RoundBox(btnR, ColAccent, ColAccentHover, 0) :: cmds
            cmds <- RenderCmd.Text(btnR.X + 20, btnR.Y + 20, 11, true, ColWhite, "Ping Sandbox") :: cmds
            let rcmds = toRendererCmds regFonts boldFonts (List.rev cmds)
            raster.Init safeW safeH
            raster.Submit rcmds
            let frame = raster.Finish ()
            RawSurface.presentWith surface (fun h _len ->
                let dst = bufAddrPtr h
                if kIsNull dst then false
                else
                    let px = frame.Px
                    let count = min (safeW * safeH) px.Length
                    for i = 0 to count - 1 do
                        kWr32 dst (i * 4<bytes>) (int px.[i])
                    true) |> ignore

        present ()
        putS "[FLATPAK] ready "; putS appId; nl ()
        let mutable pointerX = 0
        let mutable pointerY = 0
        let mutable running = true
        while running do
            let ev = RawSurface.poll surface
            match ev.Scalar with
            | -1 | 0x06000000 -> running <- false
            | s when (s >>> 24) = 0x02 ->
                pointerX <- s &&& 0xFFF
                pointerY <- (s >>> 12) &&& 0xFFF
            | BtnLeftDown ->
                if pointerX >= 18 && pointerX < 154 && pointerY >= safeH - 46 && pointerY < safeH - 14 then
                    pingCount <- pingCount + 1
                    present ()
            | _ -> ()
        RawSurface.retire surface

let startFlatpak (gpuPort: GpuPort) (winW: int) (winH: int) (appId: string) (fontsBuf: FrozenBuf) : ProcIdentity =
    let abort child =
        endpointAbort child
        if fontsBuf <> noFrozenBuf then bufFrozenReclaim fontsBuf child
    if appId = "org.gnome.Calculator" then
        let id =
            spawnWithWiring "flatpak-calc" 0 (heapSize 16777216L<bytes>) 524288L<bytes>
                (fun child ->
                    let boundGpu = gpuBindPort gpuPort child
                    if not (gpuPortAvailable boundGpu) then None
                    elif fontsBuf <> noFrozenBuf && not (bufFrozenShare fontsBuf child) then None
                    else Some (boundGpu, winW, winH, fontsBuf))
                runCalculator abort
        if int64 id = 0L then
            gpuClosePort gpuPort
            putS "[CALC] FAIL spawn\n"
        id
    else
        let id =
            spawnWithWiring "flatpak-app" 0 (heapSize 16777216L<bytes>) 524288L<bytes>
                (fun child ->
                    let boundGpu = gpuBindPort gpuPort child
                    if not (gpuPortAvailable boundGpu) then None
                    elif fontsBuf <> noFrozenBuf && not (bufFrozenShare fontsBuf child) then None
                    else Some (boundGpu, winW, winH, appId, fontsBuf))
                runGenericFlatpak abort
        if int64 id = 0L then
            gpuClosePort gpuPort
            putS "[FLATPAK] FAIL spawn\n"
        id
#endif
