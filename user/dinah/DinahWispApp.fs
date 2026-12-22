module DinahWispApp

// Capability-isolated Wisp-style Podman Container List application.
//
// - Receives its handed-in window (GpuPort, winW, winH); never spawns another
//   top-level window.
// - Renders crisp anti-aliased UI via Rbt.Renderer (Raster backend) +
//   WebFont.scalableFace from FontsBuf with NotoSans fallback.
// - Responsive layout targets both desktop (760x480) and mobile portrait (390x656).
// - Polls Containers/1 (ps, logs, restart) strictly over its delegated
//   WebNet endpoint and triggers Browser focus via integer LaunchRing IPC.
// - Zero ambient globals, zero ambient sockets or filesystem access.

open Units
open Base
open Page
open Ipc
open Net
open Proc
open RawSurface
open Rbt.Renderer
open Rbt.Renderer.Types

type Env =
    { NetFactory: WebFactory option
      ContainersCfg: ContainersSvc.Config
      AppMgr: AppManager.Client
      FontsBuf: FrozenBuf }

[<Literal>]
let private HitNone = 0
[<Literal>]
let private HitRefresh = 1
[<Literal>]
let private HitCloseLogs = 2
[<Literal>]
let private HitOpenWebBase = 100
[<Literal>]
let private HitLogsBase = 200
[<Literal>]
let private HitRestartBase = 300

[<Literal>]
let private BtnLeftDown = 0x03010110 // buttonTag (0x03000000) | down (1<<16) | BTN_LEFT (0x110)
[<Literal>]
let private BtnLeftUp = 0x03000110   // buttonTag (0x03000000) | up (0<<16)   | BTN_LEFT (0x110)
[<Literal>]
let private FocusOut = 0x05000000    // focusTag (0x05000000) | out (0)

type private HitBox =
    { Id: int
      X: int
      Y: int
      W: int
      H: int
      Name: string }

type private UiState =
    { WinW: int
      WinH: int
      RegFonts: Text.FontData list
      BoldFonts: Text.FontData list
      Raster: Backend
      Hits: ResizeArray<HitBox>
      mutable HoverId: int
      mutable PressedId: int
      mutable Containers: ContainersSvc.ContainerInfo[]
      mutable Connected: bool
      mutable LogTitle: string
      mutable LogLines: string[]
      mutable StatusText: string
      mutable StatusOk: bool
      mutable LastAutoRetryMs: int64
      mutable Dirty: bool }

// ============================================================================
// Pure-F# string helpers (rbtc-safe, explicit string annotations)
// ============================================================================

let private isSpace (c: char) = c = ' ' || c = '\t' || c = '\r' || c = '\n'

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

let private strStartsWith (s: string) (prefix: string) : bool =
    if s.Length < prefix.Length then false
    else
        let mutable ok = true
        let mutable i = 0
        while ok && i < prefix.Length do
            if s.[i] <> prefix.[i] then ok <- false
            i <- i + 1
        ok

let private truncate (s: string) (maxChars: int) : string =
    if maxChars <= 0 then ""
    elif s.Length <= maxChars then s
    elif maxChars <= 3 then s.Substring(0, maxChars)
    else s.Substring(0, maxChars - 2) + ".."

let private splitLines (s: string) : string[] =
    let out = ResizeArray<string>()
    let mutable start = 0
    for i = 0 to s.Length - 1 do
        if s.[i] = '\n' then
            let mutable stop = i
            if stop > start && s.[stop - 1] = '\r' then stop <- stop - 1
            let line = if stop > start then s.Substring(start, stop - start) else ""
            if line.Length > 0 then out.Add line
            start <- i + 1
    if start < s.Length then
        let mutable stop = s.Length
        if stop > start && s.[stop - 1] = '\r' then stop <- stop - 1
        let line = if stop > start then s.Substring(start, stop - start) else ""
        if line.Length > 0 then out.Add line
    out.ToArray()

let private isRunning (c: ContainersSvc.ContainerInfo) : bool =
    let lo = toLowerAscii c.Status
    strStartsWith lo "up" || strStartsWith lo "running"

let private isWebPort (port: int) : bool =
    port = 8080 || port = 80 || port = 443 || port = 3000 || port = 5000

// ============================================================================
// Font loading (FontsBuf RBTF pack or raw TTF -> WebFont.scalableFace + NotoSans)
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

let private loadUiFonts (fontsBuf: FrozenBuf) : Text.FontData list * Text.FontData list =
    let notoReg = NotoSans.regular ()
    let notoBold = NotoSans.bold ()
    if fontsBuf = noFrozenBuf || not (bufFrozenTake fontsBuf) then
        [ notoReg; notoBold ], [ notoBold; notoReg ]
    else
        let regOut, boldOut =
            match Fonts.openCatalog fontsBuf with
            | Some cat ->
                let view = Fonts.grant cat Fonts.allowAll
                let registry = WebFont.create ()
                let loadFace (weight: int) : Text.FontData option =
                    match Fonts.matchQuery view "sans-serif" weight false with
                    | None -> None
                    | Some info ->
                        match Fonts.readFace view info.Handle with
                        | None -> None
                        | Some bytes ->
                            let h = WebFont.register registry bytes
                            if h >= 3 then WebFont.scalableFace registry h else None
                let rOpt = loadFace 400
                let bOpt = loadFace 700
                match rOpt, bOpt with
                | Some r, Some b -> [ r; notoReg ], [ b; notoBold ]
                | Some r, None -> [ r; notoReg ], [ notoBold; r ]
                | None, Some b -> [ notoReg; b ], [ b; notoBold ]
                | None, None -> [ notoReg; notoBold ], [ notoBold; notoReg ]
            | None ->
                // Also accept a single raw TTF/OTF buffer directly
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

// ============================================================================
// Rbt.Renderer classic Tk 8.6 / wm2 UI helpers
// ============================================================================

let private textCmd (fonts: Text.FontData list) (size: float) (x: float) (baselineY: float) (color: Color) (s: string) : Cmd list =
    if s.Length = 0 then []
    else
        let runs = Text.layoutWithFallback fonts size s
        [ DrawGlyphs(vec2 x baselineY, runs, Solid color) ]

let private fillRectI (x: int) (y: int) (w: int) (h: int) (c: Color) : Cmd =
    FillRect(rect (float x) (float y) (float w) (float h), c)

let private bevelFrame (x: int) (y: int) (w: int) (h: int) (fill: Color) (tl: Color) (br: Color) (outer: Color) : Cmd list =
    [ fillRectI x y w h outer
      fillRectI (x + 1) (y + 1) (w - 2) (h - 2) fill
      fillRectI (x + 1) (y + 1) (w - 2) 1 tl
      fillRectI (x + 1) (y + 1) 1 (h - 2) tl
      fillRectI (x + 1) (y + h - 2) (w - 2) 1 br
      fillRectI (x + w - 2) (y + 1) 1 (h - 2) br ]

let private sunkenPane (x: int) (y: int) (w: int) (h: int) (fill: Color) : Cmd list =
    let colShadow = Color.rgb 106uy 106uy 106uy  // #6A6A6A
    let colHi = Color.rgb 255uy 255uy 255uy      // #FFFFFF
    let colInner = Color.rgb 51uy 51uy 51uy      // #333333
    [ fillRectI x y w 1 colShadow
      fillRectI x y 1 h colShadow
      fillRectI x (y + h - 1) w 1 colHi
      fillRectI (x + w - 1) y 1 h colHi
      fillRectI (x + 1) (y + 1) (w - 2) (h - 2) colInner
      fillRectI (x + 2) (y + 2) (w - 4) (h - 4) fill ]

let private sunkenCell (x: int) (y: int) (w: int) (h: int) (fill: Color) : Cmd list =
    let colShadow = Color.rgb 128uy 128uy 128uy  // #808080
    let colHi = Color.rgb 255uy 255uy 255uy      // #FFFFFF
    [ fillRectI x y w 1 colShadow
      fillRectI x y 1 h colShadow
      fillRectI x (y + h - 1) w 1 colHi
      fillRectI (x + w - 1) y 1 h colHi
      fillRectI (x + 1) (y + 1) (w - 2) (h - 2) fill ]

let private etchedHLine (x: int) (y: int) (w: int) : Cmd list =
    [ fillRectI x y w 1 (Color.rgb 128uy 128uy 128uy)
      fillRectI x (y + 1) w 1 (Color.rgb 255uy 255uy 255uy) ]

let private statusPill (x: int) (y: int) (w: int) (h: int) (bg: Color) (border: Color) (fg: Color) (fonts: Text.FontData list) (label: string) : Cmd list =
    let approxW = float label.Length * (9.5 * 0.62)
    let tx = float x + max 5.0 ((float w - approxW) * 0.5)
    [ fillRectI x y w h border
      fillRectI (x + 1) (y + 1) (w - 2) (h - 2) bg ]
    @ textCmd fonts 9.5 tx (float y + float h * 0.69) fg label

let private drawTkBtn
    (hits: ResizeArray<HitBox>)
    (hoverId: int)
    (pressedId: int)
    (id: int)
    (name: string)
    (x: int)
    (y: int)
    (w: int)
    (h: int)
    (isDefault: bool)
    (fg: Color)
    (fonts: Text.FontData list)
    (fontSize: float)
    (label: string)
    : Cmd list =

    hits.Add { Id = id; X = x; Y = y; W = w; H = h; Name = name }
    let pressed = pressedId = id
    let hovered = hoverId = id
    let face =
        if pressed then Color.rgb 204uy 204uy 204uy      // #CCCCCC
        elif hovered then Color.rgb 239uy 239uy 239uy    // #EFEFEF
        else Color.rgb 228uy 228uy 228uy                 // #E4E4E4
    let outer =
        if pressed || isDefault then Color.rgb 31uy 31uy 31uy // #1F1F1F
        elif hovered then Color.rgb 48uy 48uy 48uy
        else Color.rgb 80uy 80uy 80uy                         // #505050
    let hi = Color.rgb 255uy 255uy 255uy                 // #FFFFFF
    let sh = Color.rgb 112uy 112uy 112uy                 // #707070
    let tl = if pressed then sh else hi
    let br = if pressed then hi else sh
    let off = if pressed then 1.0 else 0.0
    let approxW = float label.Length * (fontSize * 0.56)
    let tx = float x + max 5.0 ((float w - approxW) * 0.5) + off
    let baseline = float y + float h * 0.66 + off
    bevelFrame x y w h face tl br outer
    @ textCmd fonts fontSize tx baseline fg label

let private renderUi (st: UiState) : Framebuffer =
    let w = max 240 st.WinW
    let h = max 200 st.WinH
    let compact = w < 520
    let pad = if compact then 8 else 10
    let headerH = if compact then 52 else 44
    let footerH = 26

    st.Hits.Clear()

    // Classic Tk 8.6 / wm2 palette
    let colWinBg = Color.rgb 217uy 217uy 217uy       // #D9D9D9
    let colHeaderBg = Color.rgb 226uy 226uy 226uy    // #E2E2E2
    let colBadgeBg = Color.rgb 220uy 220uy 220uy     // #DCDCDC
    let colPaneBg = Color.rgb 255uy 255uy 255uy      // #FFFFFF
    let colColHdrBg = Color.rgb 228uy 228uy 228uy    // #E4E4E4
    let colColHdrRule = Color.rgb 168uy 168uy 168uy  // #A8A8A8
    let colRule = Color.rgb 200uy 200uy 200uy        // #C8C8C8
    let colInk = Color.rgb 17uy 17uy 17uy            // #111111
    let colText = Color.rgb 51uy 51uy 51uy           // #333333
    let colMuted = Color.rgb 85uy 85uy 85uy          // #555555
    let colRunBg = Color.rgb 226uy 242uy 230uy       // #E2F2E6
    let colRunBorder = Color.rgb 29uy 111uy 66uy     // #1D6F42
    let colRunFg = Color.rgb 20uy 83uy 45uy          // #14532D
    let colStopBg = Color.rgb 253uy 232uy 232uy      // #FDE8E8
    let colStopFg = Color.rgb 153uy 27uy 27uy        // #991B1B
    let colRestartFg = Color.rgb 127uy 29uy 29uy     // #7F1D1D
    let colLogBg = Color.rgb 247uy 247uy 245uy       // #F7F7F5
    let colLogFg = Color.rgb 30uy 36uy 48uy          // #1E2430
    let colWhite = Color.rgb 255uy 255uy 255uy       // #FFFFFF

    let mutable cmds =
        [ Clear colWinBg
          // Header strip with bottom etched bevel
          fillRectI 0 0 w headerH colHeaderBg ]
    cmds <- cmds @ etchedHLine 0 (headerH - 2) w

    // Title + sunken/etched badge
    cmds <- cmds @ textCmd st.BoldFonts (if compact then 13.5 else 14.5) (float (if compact then pad else pad + 2)) (if compact then 22.0 else 27.0) colInk "Podman Containers"
    if compact then
        cmds <- cmds @ sunkenCell pad 28 196 18 colBadgeBg
        cmds <- cmds @ textCmd st.RegFonts 9.5 (float (pad + 7)) 40.5 colText "Containers/1 · Dinah + Wisp"
    else
        let badgeX = pad + 156
        let badgeW = 186
        cmds <- cmds @ sunkenCell badgeX 11 badgeW 22 colBadgeBg
        cmds <- cmds @ textCmd st.RegFonts 10.5 (float (badgeX + 9)) 26.0 colText "Containers/1 · Dinah + Wisp"

    // 3D raised Refresh button
    let refW = if compact then 72 else 80
    let refH = 26
    let refX = w - pad - refW
    let refY = (headerH - 2 - refH) / 2
    cmds <- cmds @ drawTkBtn st.Hits st.HoverId st.PressedId HitRefresh "" refX refY refW refH
                       false colInk st.BoldFonts 11.0 "Refresh"

    // Reserve bottom log drawer if active
    let fy = h - footerH
    let drawerVisible = st.LogTitle.Length > 0
    let maxDrawerH = if compact then 170 else 154
    let drawerH = if drawerVisible then min maxDrawerH (max 108 (h - headerH - footerH - 130)) else 0
    let listTop = headerH + 8
    let listBottom = fy - (if drawerVisible then drawerH + 12 else 8)

    // Sunken white list pane
    let paneX = pad
    let paneY = listTop
    let paneW = w - pad * 2
    let paneH = max 60 (listBottom - listTop)
    cmds <- cmds @ sunkenPane paneX paneY paneW paneH colPaneBg

    let inX = paneX + 2
    let inY = paneY + 2
    let inW = paneW - 4
    let inH = paneH - 4

    // Subtle classic Tk column header strip on desktop
    let colHdrH = if compact then 0 else 22
    if not compact then
        cmds <- cmds @ [ fillRectI inX inY inW colHdrH colColHdrBg
                         fillRectI inX inY inW 1 colWhite
                         fillRectI inX (inY + colHdrH - 1) inW 1 colColHdrRule ]
        cmds <- cmds @ textCmd st.BoldFonts 9.5 (float (inX + 14)) (float (inY + 15)) colText "CONTAINER · STATE · IMAGE · VMNET ENDPOINT"
        cmds <- cmds @ textCmd st.BoldFonts 9.5 (float (inX + inW - 60)) (float (inY + 15)) colText "ACTIONS"

    // Container rows inside the sunken white pane
    let rowStartY = inY + colHdrH
    let rowLimitY = inY + inH
    if st.Containers.Length = 0 then
        let headline =
            if st.Connected then "No containers running"
            else "Connecting to vmnet control agent..."
        let sub =
            if st.Connected then "Click Refresh to query Containers/1 again."
            else "Waiting for 10.0.100.2:23750 (auto-retry every 2s)"
        cmds <- cmds @ textCmd st.BoldFonts 12.5 (float (inX + 16)) (float (rowStartY + 32)) colInk headline
        cmds <- cmds @ textCmd st.RegFonts 11.0 (float (inX + 16)) (float (rowStartY + 52)) colMuted sub
    else
        let rowH = if compact then 102 else 72
        let mutable ry = rowStartY
        for i = 0 to st.Containers.Length - 1 do
            if ry + rowH <= rowLimitY + 2 then
                let c = st.Containers.[i]
                let running = isRunning c

                // Crisp left status stripe inside the row
                let stripeCol = if running then colRunBorder else colStopFg
                cmds <- cmds @ [ fillRectI inX ry 3 (rowH - 1) stripeCol ]

                // Bottom separator rule (#C8C8C8)
                cmds <- cmds @ [ fillRectI inX (ry + rowH - 1) inW 1 colRule ]

                // Name + RUNNING/STOPPED pill
                let nx = inX + 14
                let ny = ry + (if compact then 23 else 24)
                cmds <- cmds @ textCmd st.BoldFonts 13.5 (float nx) (float ny) colInk (truncate c.Name (if compact then 20 else 24))
                let pillX = nx + min 180 (c.Name.Length * 9 + 14)
                let pillW = 66
                let pillH = 19
                let pillY = ry + (if compact then 9 else 10)
                let pillBg = if running then colRunBg else colStopBg
                let pillBorder = if running then colRunBorder else colStopFg
                let pillFg = if running then colRunFg else colStopFg
                let pillLbl = if running then "RUNNING" else "STOPPED"
                cmds <- cmds @ statusPill pillX pillY pillW pillH pillBg pillBorder pillFg st.BoldFonts pillLbl

                // Image (#333333) + routed IP & uptime (#555555)
                let addr =
                    if c.Ip.Length > 0 && c.Port > 0 then c.Ip + ":" + string c.Port
                    elif c.Ip.Length > 0 then c.Ip
                    else "vmnet"
                if compact then
                    cmds <- cmds @ textCmd st.RegFonts 11.0 (float nx) (float (ry + 42)) colText (truncate c.Image 34)
                    cmds <- cmds @ textCmd st.RegFonts 10.5 (float nx) (float (ry + 58)) colMuted (addr + "  ·  " + truncate c.Uptime 18)
                else
                    cmds <- cmds @ textCmd st.RegFonts 11.0 (float nx) (float (ry + 42)) colText (truncate c.Image 52)
                    cmds <- cmds @ textCmd st.RegFonts 10.5 (float nx) (float (ry + 58)) colMuted (addr + "   ·   " + truncate c.Uptime 24)

                // 3D raised Tk 8.6 action buttons
                let btnH = 26
                let hasWeb = isWebPort c.Port
                if compact then
                    let by = ry + rowH - btnH - 9
                    let mutable bx = nx
                    if hasWeb then
                        let bw = 82
                        cmds <- cmds @ drawTkBtn st.Hits st.HoverId st.PressedId (HitOpenWebBase + i) c.Name bx by bw btnH
                                           true colInk st.BoldFonts 10.5 "Open Web"
                        bx <- bx + bw + 6
                    let lw = 58
                    cmds <- cmds @ drawTkBtn st.Hits st.HoverId st.PressedId (HitLogsBase + i) c.Name bx by lw btnH
                                       false colInk st.BoldFonts 10.5 "Logs"
                    bx <- bx + lw + 6
                    let rw = 68
                    cmds <- cmds @ drawTkBtn st.Hits st.HoverId st.PressedId (HitRestartBase + i) c.Name bx by rw btnH
                                       false colRestartFg st.BoldFonts 10.5 "Restart"
                else
                    let by = ry + (rowH - btnH) / 2
                    let mutable rx = inX + inW - 12
                    let rw = 72
                    rx <- rx - rw
                    cmds <- cmds @ drawTkBtn st.Hits st.HoverId st.PressedId (HitRestartBase + i) c.Name rx by rw btnH
                                       false colRestartFg st.BoldFonts 10.5 "Restart"
                    rx <- rx - 6
                    let lw = 58
                    rx <- rx - lw
                    cmds <- cmds @ drawTkBtn st.Hits st.HoverId st.PressedId (HitLogsBase + i) c.Name rx by lw btnH
                                       false colInk st.BoldFonts 10.5 "Logs"
                    if hasWeb then
                        rx <- rx - 6
                        let bw = 86
                        rx <- rx - bw
                        cmds <- cmds @ drawTkBtn st.Hits st.HoverId st.PressedId (HitOpenWebBase + i) c.Name rx by bw btnH
                                           true colInk st.BoldFonts 10.5 "Open Web"

            ry <- ry + rowH

    // Sunken bottom Log Viewer drawer
    if drawerVisible then
        let dx = pad
        let dw = w - pad * 2
        let dy = fy - 6 - drawerH
        let hdrH = 26
        cmds <- cmds @ bevelFrame dx dy dw hdrH colHeaderBg colWhite (Color.rgb 128uy 128uy 128uy) (Color.rgb 80uy 80uy 80uy)
        cmds <- cmds @ textCmd st.BoldFonts 10.5 (float (dx + 8)) (float (dy + 17)) colInk ("Logs · " + st.LogTitle)
        cmds <- cmds @ drawTkBtn st.Hits st.HoverId st.PressedId HitCloseLogs "" (dx + dw - 58) (dy + 3) 54 20
                           false colInk st.BoldFonts 10.0 "Close"
        cmds <- cmds @ sunkenPane dx (dy + hdrH) dw (drawerH - hdrH) colLogBg
        let maxLines = max 1 ((drawerH - hdrH - 12) / 14)
        let startIdx = max 0 (st.LogLines.Length - maxLines)
        let maxCols = max 24 ((dw - 20) / 6)
        let mutable ly = dy + hdrH + 14
        for li = startIdx to st.LogLines.Length - 1 do
            if ly <= dy + drawerH - 8 then
                let line = truncate st.LogLines.[li] maxCols
                cmds <- cmds @ textCmd st.RegFonts 10.5 (float (dx + 8)) (float ly) colLogFg line
                ly <- ly + 14

    // Classic sunken status bar at bottom
    cmds <- cmds @ [ fillRectI 0 fy w footerH colWinBg ]
    cmds <- cmds @ etchedHLine 0 fy w
    let cellY = fy + 4
    let cellH = footerH - 7
    if compact then
        let rightW = if w >= 340 then 104 else 0
        let leftW = if rightW > 0 then w - rightW - 12 else w - 8
        cmds <- cmds @ sunkenCell 4 cellY leftW cellH colWinBg
        cmds <- cmds @ textCmd st.RegFonts 10.0 10.0 (float (cellY + 13)) colText "CapRpc · 0 ambient · vmnet"
        if rightW > 0 then
            let rx = 4 + leftW + 4
            let statusCol = if st.StatusOk then colRunFg else colStopFg
            cmds <- cmds @ sunkenCell rx cellY rightW cellH colWinBg
            cmds <- cmds @ textCmd st.BoldFonts 10.0 (float (rx + 6)) (float (cellY + 13)) statusCol (truncate st.StatusText 14)
    else
        let rightW = 152
        let leftW = w - rightW - 12
        cmds <- cmds @ sunkenCell 4 cellY leftW cellH colWinBg
        cmds <- cmds @ textCmd st.RegFonts 10.5 11.0 (float (cellY + 13)) colText "shape-cached CapRpc · 0 ambient sockets · vmnet 10.0.100.0/24"
        let rx = 4 + leftW + 4
        let statusCol = if st.StatusOk then colRunFg else colStopFg
        let stTxt = truncate st.StatusText 24
        cmds <- cmds @ sunkenCell rx cellY rightW cellH colWinBg
        cmds <- cmds @ textCmd st.BoldFonts 10.5 (float (rx + 8)) (float (cellY + 13)) statusCol stTxt

    st.Raster.Init w h
    st.Raster.Submit cmds
    st.Raster.Finish ()

let private presentUi (surface: RawSurface.Client) (st: UiState) : bool =
    let frame = renderUi st
    st.Dirty <- false
    RawSurface.presentWith surface (fun h _len ->
        let dst = bufAddrPtr h
        if kIsNull dst then false
        else
            let px = frame.Px
            let count = min (st.WinW * st.WinH) px.Length
            for i = 0 to count - 1 do
                kWr32 dst (i * 4<bytes>) (int px.[i])
            true)

let private hitTest (hits: ResizeArray<HitBox>) (x: int) (y: int) : HitBox option =
    let mutable found = None
    let mutable i = hits.Count - 1
    while found.IsNone && i >= 0 do
        let b = hits.[i]
        if x >= b.X && x < b.X + b.W && y >= b.Y && y < b.Y + b.H then
            found <- Some b
        i <- i - 1
    found

// ============================================================================
// Live Containers/1 actions
// ============================================================================

let private refreshContainers (netOpt: NetEndpoint option) (cfg: ContainersSvc.Config) (st: UiState) =
    match netOpt with
    | None ->
        st.Connected <- false
        st.StatusText <- "offline (no vmnet)"
        st.StatusOk <- false
    | Some ep ->
        match ContainersSvc.ps ep cfg with
        | Ok items ->
            st.Connected <- true
            st.Containers <- items
            let mutable runCount = 0
            for i = 0 to items.Length - 1 do
                if isRunning items.[i] then runCount <- runCount + 1
            st.StatusText <-
                if runCount = items.Length then string runCount + " running"
                else string runCount + "/" + string items.Length + " running"
            st.StatusOk <- (items.Length = 0 || runCount > 0)
        | Error msg ->
            st.Connected <- false
            st.StatusText <- msg
            st.StatusOk <- false
    st.Dirty <- true

let private fetchLogs (netOpt: NetEndpoint option) (cfg: ContainersSvc.Config) (name: string) (st: UiState) =
    match netOpt with
    | None ->
        st.StatusText <- "offline (no vmnet)"
        st.StatusOk <- false
    | Some ep ->
        match ContainersSvc.logs ep cfg name with
        | Ok raw ->
            st.LogTitle <- name
            let rows = splitLines raw
            st.LogLines <- if rows.Length > 0 then rows else [| "(no log output)" |]
            st.StatusText <- "logs: " + name
            st.StatusOk <- true
        | Error msg ->
            st.LogTitle <- name
            st.LogLines <- [| "ERR: " + msg |]
            st.StatusText <- "logs failed"
            st.StatusOk <- false
    st.Dirty <- true

let private restartContainer (netOpt: NetEndpoint option) (cfg: ContainersSvc.Config) (name: string) (st: UiState) =
    match netOpt with
    | None ->
        st.StatusText <- "offline (no vmnet)"
        st.StatusOk <- false
    | Some ep ->
        match ContainersSvc.restart ep cfg name with
        | Ok _ ->
            refreshContainers netOpt cfg st
            st.StatusText <- "restarted " + name
            st.StatusOk <- true
        | Error msg ->
            st.StatusText <- "restart err: " + msg
            st.StatusOk <- false
    st.Dirty <- true

// ============================================================================
// Worker loop & spawn wiring
// ============================================================================

let private run (gpuPort: GpuPort, winW: int, winH: int, netOpt: NetEndpoint option, cfg: ContainersSvc.Config, appMgr: AppManager.Client, fontsBuf: FrozenBuf) =
    bufCapStrict ()
    let safeW = max 240 winW
    let safeH = max 200 winH
    let (regFonts, boldFonts) = loadUiFonts fontsBuf

    match RawSurface.openClient gpuPort safeW safeH with
    | None ->
        putS "[DINAH-WISP] FAIL window open\n"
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

        let st =
            { WinW = safeW
              WinH = safeH
              RegFonts = regFonts
              BoldFonts = boldFonts
              Raster = Raster.create ()
              Hits = ResizeArray<HitBox>()
              HoverId = HitNone
              PressedId = HitNone
              Containers = [||]
              Connected = false
              LogTitle = ""
              LogLines = [||]
              StatusText = if netReady then "Syncing..." else "offline mode"
              StatusOk = netReady
              LastAutoRetryMs = int64 (nowMs ())
              Dirty = true }

        refreshContainers activeNet cfg st
        presentUi surface st |> ignore
        putS "[DINAH-WISP] ready\n"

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
                let newHover =
                    match hitTest st.Hits pointerX pointerY with
                    | Some b -> b.Id
                    | None -> HitNone
                if newHover <> st.HoverId then
                    st.HoverId <- newHover
                    st.Dirty <- true
            | BtnLeftDown ->
                match hitTest st.Hits pointerX pointerY with
                | None -> ()
                | Some b ->
                    st.PressedId <- b.Id
                    if b.Id = HitRefresh then
                        refreshContainers activeNet cfg st
                    elif b.Id = HitCloseLogs then
                        st.LogTitle <- ""
                        st.LogLines <- [||]
                        st.PressedId <- HitNone
                        st.Dirty <- true
                    elif b.Id >= HitOpenWebBase && b.Id < HitLogsBase then
                        if not (AppManager.clientAvailable appMgr) then
                            st.StatusText <- "AppManager/1 not wired"
                            st.StatusOk <- false
                        else
                            let ok = AppManager.activate appMgr "browser" 1
                            st.StatusText <- if ok then "Opened Browser" else "Browser unavailable"
                            st.StatusOk <- ok
                        st.Dirty <- true
                    elif b.Id >= HitLogsBase && b.Id < HitRestartBase then
                        fetchLogs activeNet cfg b.Name st
                    elif b.Id >= HitRestartBase then
                        restartContainer activeNet cfg b.Name st
            | BtnLeftUp | FocusOut ->
                if st.PressedId <> HitNone then
                    st.PressedId <- HitNone
                    st.Dirty <- true
            | 0x01010013 -> // 'R' key -> refresh
                refreshContainers activeNet cfg st
            | 0x01010001 -> // Escape -> close log drawer if open
                if st.LogTitle.Length > 0 then
                    st.LogTitle <- ""
                    st.LogLines <- [||]
                    st.Dirty <- true
            | _ -> ()

            // Auto-retry every ~2s if initially unreachable
            if not st.Connected && netReady then
                let now = int64 (nowMs ())
                if now - st.LastAutoRetryMs >= 2000L then
                    st.LastAutoRetryMs <- now
                    refreshContainers activeNet cfg st

            if st.Dirty then
                presentUi surface st |> ignore

        RawSurface.retire surface
        AppManager.closeClient appMgr
        if netReady then
            match netOpt with
            | Some ep -> netCloseEndpoint ep
            | None -> ()

let start (gpuPort: GpuPort) (winW: int) (winH: int) (env: Env) : ProcIdentity =
    let abort child =
        endpointAbort child
        if env.FontsBuf <> noFrozenBuf then bufFrozenReclaim env.FontsBuf child
    let id =
        spawnWithWiring "dinah-wisp" 0 (heapSize 16777216L<bytes>) 524288L<bytes>
            (fun child ->
                let boundGpu = gpuBindPort gpuPort child
                let movedAppMgr =
                    if AppManager.clientAvailable env.AppMgr then AppManager.moveClient env.AppMgr child
                    else AppManager.emptyClient
                if not (gpuPortAvailable boundGpu) then None
                elif env.FontsBuf <> noFrozenBuf && not (bufFrozenShare env.FontsBuf child) then None
                else
                    let boundNet =
                        match env.NetFactory with
                        | Some f -> Some (netWebDelegate f child)
                        | None -> None
                    Some (boundGpu, winW, winH, boundNet, env.ContainersCfg, movedAppMgr, env.FontsBuf))
            run abort
    if int64 id = 0L then
        gpuClosePort gpuPort
        AppManager.closeClient env.AppMgr
        putS "[DINAH-WISP] FAIL spawn\n"
    id
