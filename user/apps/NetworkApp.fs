module NetworkApp

// Interactive Wi-Fi & Network Manager GUI application.
//
// Classic wm2 / light-Tk styling matching OsPanel and DinahReplApp.
// Wi-Fi state and commands use WifiMgr's shared page + ring. The Log button
// gets a dedicated AppManager lane restricted to Logs.

open Rbt.Renderer
open Rbt.Renderer.Types

[<Literal>]
let WinW = 540
[<Literal>]
let WinH = 440

[<Literal>]
let private BtnLeftDown = 0x03010110 // buttonTag (0x03000000) | down (1<<16) | BTN_LEFT (0x110)

// Hitbox IDs
[<Literal>]
let private HitNone = 0
[<Literal>]
let private HitScan = 1
[<Literal>]
let private HitDhcp = 2
[<Literal>]
let private HitDisconnect = 3
[<Literal>]
let private HitConnect = 4
[<Literal>]
let private HitShowPass = 5
[<Literal>]
let private HitSsidField = 6
[<Literal>]
let private HitPassField = 7
[<Literal>]
let private HitLog = 8
[<Literal>]
let WifiLogArg = 2
[<Literal>]
let private HitRowBase = 100

[<Literal>]
let private FocusNone = 0
[<Literal>]
let private FocusSsid = 1
[<Literal>]
let private FocusPass = 2

[<Literal>]
let private MaxSsid = 32
[<Literal>]
let private MaxPass = 63

[<Literal>]
let private Card = 1
[<Literal>]
let private Toolbar = 2
[<Literal>]
let private Networks = 4
[<Literal>]
let private Form = 8
[<Literal>]
let private Footer = 16
[<Literal>]
let private All = 31

let private hitRegion id =
    if id >= HitRowBase then Networks
    elif id = HitShowPass || id = HitConnect || id = HitPassField || id = HitSsidField then Form
    elif id = HitNone then 0
    else Toolbar

type private HitBox =
    { Id: int
      X: int
      Y: int
      W: int
      H: int }

type private ScanRow =
    { Ssid: string
      Rssi: int
      Chan: int
      Sec: int }

type private UiState =
    { WinW: int
      WinH: int
      RegFonts: Text.FontData list
      BoldFonts: Text.FontData list
      Raster: Backend
      ToolHits: ResizeArray<HitBox>
      ListHits: ResizeArray<HitBox>
      FormHits: ResizeArray<HitBox>
      mutable HoverId: int
      mutable LastWifiGen: int
      mutable LastScanGen: int
      mutable State: int
      mutable HasAdapter: bool
      mutable RadioFailed: bool
      mutable CurSsid: string
      mutable Ip: int
      mutable Gw: int
      mutable Prefix: int
      mutable StatusMsg: string
      mutable Networks: ScanRow[]
      mutable SelectedIdx: int
      mutable SsidInput: string
      mutable PassInput: string
      mutable ShowPass: bool
      mutable FocusField: int
      mutable Dirty: int
      mutable Pending: int
      Repairs: int[] }

let private dirty (st: UiState) mask = st.Dirty <- st.Dirty ||| mask

let private intToDec (v: int) : string =
    if v = 0 then "0"
    elif v = -2147483648 then "-2147483648"
    else
        let neg = v < 0
        let mutable n = if neg then -v else v
        let mutable out = ""
        while n > 0 do
            out <- string (char (48 + (n % 10))) + out
            n <- n / 10
        if neg then "-" + out else out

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

let private loadFonts (fontPack: FrozenBuf) : Text.FontData list * Text.FontData list =
    let notoReg = NotoSans.regular ()
    let notoBold = NotoSans.bold ()
    let fallbackReg = [ notoReg; notoBold ]
    let fallbackBold = [ notoBold; notoReg ]
    if fontPack = noFrozenBuf || not (bufFrozenTake fontPack) then
        putS "[NETWORK-APP] fonts: built-in Noto Sans regular/bold (no pack)\n"
        fallbackReg, fallbackBold
    else
        let result =
            match Fonts.openCatalog fontPack with
            | None ->
                putS "[NETWORK-APP] fonts: built-in Noto Sans regular/bold (invalid catalog)\n"
                fallbackReg, fallbackBold
            | Some cat ->
                let view = Fonts.grant cat (Fonts.filterByGenerics [Fonts.SansSerif])
                let registry = WebFont.create ()
                let loadWeight weight =
                    match Fonts.defaultFace view with
                    | None -> None
                    | Some defInfo ->
                        match Fonts.matchQuery view defInfo.Family weight false with
                        | None -> None
                        | Some info ->
                            match Fonts.readFace view info.Handle with
                            | None -> None
                            | Some bytes ->
                                let h = WebFont.register registry bytes
                                let face = if h >= 3 then WebFont.scalableFace registry h else None
                                if face.IsSome then
                                    putS "[NETWORK-APP] font "; putd weight; putS ": "; putS info.Family
                                    putS " weight="; putd info.Weight; putS " fallback=Noto Sans\n"
                                face
                match loadWeight 400, loadWeight 700 with
                | Some r, Some b -> [ r; notoReg ], [ b; notoBold ]
                | Some r, None ->
                    putS "[NETWORK-APP] bold unavailable; reusing regular\n"
                    [ r; notoReg ], [ r; notoBold ]
                | None, Some b ->
                    putS "[NETWORK-APP] regular: built-in Noto Sans\n"
                    [ notoReg; b ], [ b; notoBold ]
                | None, None ->
                    putS "[NETWORK-APP] fonts: built-in Noto Sans regular/bold (no scalable face)\n"
                    fallbackReg, fallbackBold
        bufFrozenRelease fontPack
        result

let private syncFromWifiMgr (st: UiState) =
    let prevState = st.State
    let prevSsid = st.CurSsid
    let prevAdapter = st.HasAdapter
    let prevFailed = st.RadioFailed
    let prevIp = st.Ip
    let prevGw = st.Gw
    let prevPrefix = st.Prefix
    let prevMsg = st.StatusMsg
    st.LastWifiGen <- WifiMgr.getGen ()
    st.State <- WifiMgr.getState ()
    st.HasAdapter <- WifiMgr.hasAdapter ()
    st.RadioFailed <- WifiMgr.radioFailed ()
    st.CurSsid <- WifiMgr.getSsid ()
    st.Ip <- WifiMgr.getIp ()
    st.Gw <- WifiMgr.getGateway ()
    st.Prefix <- WifiMgr.getPrefix ()
    st.StatusMsg <- WifiMgr.getStatusMsg ()
    let adapterChanged = prevAdapter <> st.HasAdapter || prevFailed <> st.RadioFailed
    let linkChanged = prevState <> st.State || prevSsid <> st.CurSsid || adapterChanged
    if linkChanged || prevIp <> st.Ip || prevGw <> st.Gw || prevPrefix <> st.Prefix || prevMsg <> st.StatusMsg then
        dirty st Card
    if adapterChanged then dirty st Footer
    let gen = WifiMgr.getScanGen ()
    if gen <> st.LastScanGen then
        st.LastScanGen <- gen
        let count = WifiMgr.getScanCount ()
        if count <> st.Networks.Length then dirty st Toolbar
        let selected = st.SelectedIdx
        st.SelectedIdx <- -1
        let rows = Array.init count (fun i ->
            let struct (ssid, rssi, chan, sec) = WifiMgr.getScanEntry i
            if selected >= 0 && st.Networks.[selected].Ssid = ssid then st.SelectedIdx <- i
            { Ssid = ssid; Rssi = rssi; Chan = chan; Sec = sec })
        st.Networks <- rows
        dirty st Networks
    elif linkChanged then dirty st Networks

let private addFill (acc: Cmd list) (x: int) (y: int) (w: int) (h: int) (color: Color) : Cmd list =
    if w <= 0 || h <= 0 then acc
    else FillRect(rect (float x) (float y) (float w) (float h), color) :: acc

let private addText (acc: Cmd list) (fonts: Text.FontData list) (size: float) (x: float) (baselineY: float) (color: Color) (s: string) : Cmd list =
    if s.Length = 0 then acc
    else
        let runs = Text.layoutWithFallback fonts size s
        DrawGlyphs(vec2 x baselineY, runs, Solid color) :: acc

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
    (isPrimary: bool)
    : Cmd list =
    hits.Add { Id = id; X = x; Y = y; W = w; H = h }
    let colOuter = if isPrimary then Color.rgb 32uy 64uy 112uy else Color.rgb 85uy 85uy 85uy
    let colHi = if isPrimary then Color.rgb 120uy 162uy 220uy else Color.white
    let colShadow = if isPrimary then Color.rgb 28uy 56uy 96uy else Color.rgb 112uy 112uy 112uy
    let colFace =
        if isPrimary then
            if hoverId = id then Color.rgb 56uy 102uy 164uy else Color.rgb 43uy 84uy 140uy
        else
            if hoverId = id then Color.rgb 239uy 239uy 239uy else Color.rgb 228uy 228uy 228uy
    let colFg = if isPrimary then Color.white else Color.rgb 17uy 17uy 17uy
    let tw = Text.measureWidthWithFallback fonts fontSize label
    let tx = float x + max 3.0 ((float w - tw) * 0.5)
    let baseline = float y + float h * 0.68
    let mutable c = acc
    c <- addFill c x y w h colOuter
    c <- addFill c (x + 1) (y + 1) (w - 2) (h - 2) colFace
    c <- addFill c (x + 1) (y + 1) (w - 2) 1 colHi
    c <- addFill c (x + 1) (y + 1) 1 (h - 2) colHi
    c <- addFill c (x + 1) (y + h - 2) (w - 2) 1 colShadow
    c <- addFill c (x + w - 2) (y + 1) 1 (h - 2) colShadow
    c <- addText c fonts fontSize tx baseline colFg label
    c

let private addTkSunkenBox (acc: Cmd list) (x: int) (y: int) (w: int) (h: int) (bg: Color) (focused: bool) : Cmd list =
    let colShadow = if focused then Color.rgb 43uy 108uy 176uy else Color.rgb 106uy 106uy 106uy
    let colInnerShadow = if focused then Color.rgb 96uy 148uy 208uy else Color.rgb 164uy 164uy 164uy
    let colInnerLight = Color.rgb 234uy 234uy 234uy
    let colHi = if focused then Color.rgb 43uy 108uy 176uy else Color.white
    let mutable c = acc
    c <- addFill c x y w h bg
    c <- addFill c x y w 1 colShadow
    c <- addFill c x y 1 h colShadow
    c <- addFill c (x + 1) (y + 1) (w - 2) 1 colInnerShadow
    c <- addFill c (x + 1) (y + 1) 1 (h - 2) colInnerShadow
    c <- addFill c x (y + h - 1) w 1 colHi
    c <- addFill c (x + w - 1) y 1 h colHi
    c <- addFill c (x + 1) (y + h - 2) (w - 2) 1 colInnerLight
    c <- addFill c (x + w - 2) (y + 1) 1 (h - 2) colInnerLight
    c

let private addSignalBars (acc: Cmd list) (x: int) (y: int) (rssi: int) : Cmd list =
    let level =
        if rssi = 0 then 0
        elif rssi >= -55 then 4
        elif rssi >= -67 then 3
        elif rssi >= -78 then 2
        else 1
    let activeCol =
        if level >= 3 then Color.rgb 36uy 148uy 68uy
        elif level = 2 then Color.rgb 208uy 136uy 24uy
        else Color.rgb 192uy 52uy 52uy
    let idleCol = Color.rgb 198uy 198uy 192uy
    let mutable c = acc
    for b = 0 to 3 do
        let bh = 4 + b * 3
        let bx = x + b * 5
        let by = y + (13 - bh)
        c <- addFill c bx by 3 bh (if b < level then activeCol else idleCol)
    c

let private maskPassword (s: string) : string =
    let mutable out = ""
    for _ = 0 to s.Length - 1 do
        out <- out + "*"
    out

let private truncateStr (s: string) (maxChars: int) : string =
    if s.Length <= maxChars then s
    elif maxChars <= 3 then s.Substring(0, max 0 maxChars)
    else s.Substring(0, maxChars - 2) + ".."

let private hitTest (st: UiState) (x: int) (y: int) : int =
    let hits = if y < 132 then st.ToolHits elif y < st.WinH - 108 then st.ListHits else st.FormHits
    let mutable found = HitNone
    let mutable i = hits.Count - 1
    while found = HitNone && i >= 0 do
        let b = hits.[i]
        if x >= b.X && x < b.X + b.W && y >= b.Y && y < b.Y + b.H then
            found <- b.Id
        i <- i - 1
    found

let private colWinBg = Color.rgb 217uy 217uy 217uy
let private colPaneBg = Color.white
let private colInk = Color.rgb 17uy 17uy 17uy
let private colMuted = Color.rgb 88uy 88uy 82uy

let private renderCard (st: UiState) =
    let w = st.WinW
    let colCardBg = Color.rgb 244uy 244uy 240uy
    let colBlue = Color.rgb 32uy 82uy 148uy
    let colGreen = Color.rgb 36uy 156uy 68uy
    let colAmber = Color.rgb 208uy 136uy 24uy
    let colGray = Color.rgb 136uy 136uy 130uy

    let mutable c = []

    // ---- 1. Status card ----
    let cardX = 10
    let cardY = 8
    let cardW = max 200 (w - 20)
    let cardH = 82
    c <- addTkSunkenBox c cardX cardY cardW cardH colCardBg false

    let dotCol =
        if st.State = WifiMgr.StateOnline || st.State = WifiMgr.StateConnected || st.Ip <> 0 then colGreen
        elif st.State = WifiMgr.StateScanning || st.State = WifiMgr.StateConnecting then colAmber
        else colGray
    c <- addFill c (cardX + 10) (cardY + 12) 10 10 (Color.rgb 0uy 0uy 0uy)
    c <- addFill c (cardX + 11) (cardY + 13) 8 8 dotCol

    let titleText =
        let sn = WifiMgr.stateName st.State
        if st.CurSsid.Length > 0 && (st.State = WifiMgr.StateConnected || st.State = WifiMgr.StateOnline || st.State = WifiMgr.StateConnecting) then
            sn + "  —  " + st.CurSsid
        elif (not st.HasAdapter || st.RadioFailed) && st.Ip <> 0 then
            "Online (Wired Ethernet)"
        else sn
    c <- addText c st.BoldFonts 13.0 (float (cardX + 26)) (float (cardY + 21)) colInk (truncateStr titleText 44)

    let ipLine =
        if st.Ip <> 0 then
            let pfx = if st.Prefix > 0 then "/" + intToDec st.Prefix else ""
            "IP: " + WifiMgr.formatIpv4 st.Ip + pfx + "    GW: " + WifiMgr.formatIpv4 st.Gw
        else
            "IP: (unassigned)"
    c <- addText c st.RegFonts 12.0 (float (cardX + 12)) (float (cardY + 41)) colInk ipLine

    if st.Ip <> 0 then
        let sshHint = "SSH: ssh root@" + WifiMgr.formatIpv4 st.Ip
        c <- addText c st.BoldFonts 12.0 (float (cardX + 12)) (float (cardY + 58)) colBlue sshHint
    else
        let hint =
            if st.RadioFailed then "Wi-Fi card detected; driver unavailable"
            elif st.HasAdapter then "Select a network below and click Connect"
            else "No Wi-Fi card detected; monitoring wired links"
        c <- addText c st.RegFonts 11.5 (float (cardX + 12)) (float (cardY + 58)) colMuted hint

    c <- addText c st.RegFonts 11.0 (float (cardX + 12)) (float (cardY + 74)) colMuted (truncateStr st.StatusMsg 66)

    List.rev c

let private renderToolbar (st: UiState) =
    let w = st.WinW
    let tbY = 98
    let tbH = 26
    st.ToolHits.Clear()
    let mutable c = addFill [] 0 tbY w tbH colWinBg
    c <- addTkButton c st.ToolHits st.HoverId HitScan 10 tbY 84 tbH st.BoldFonts 12.0 "Scan" false
    c <- addTkButton c st.ToolHits st.HoverId HitDhcp 102 tbY 84 tbH st.RegFonts 12.0 "DHCP" false
    c <- addTkButton c st.ToolHits st.HoverId HitDisconnect 194 tbY 96 tbH st.RegFonts 12.0 "Disconnect" false
    c <- addTkButton c st.ToolHits st.HoverId HitLog 298 tbY 56 tbH st.RegFonts 12.0 "Log" false

    let scanLabel =
        if st.Networks.Length = 1 then "1 network"
        else intToDec st.Networks.Length + " networks"
    c <- addText c st.RegFonts 11.5 (float (w - 92)) (float (tbY + 17)) colMuted scanLabel

    List.rev c

let private renderNetworks (st: UiState) =
    st.ListHits.Clear()
    let mutable c = []
    let colHdrBg = Color.rgb 228uy 228uy 224uy
    let colRule = Color.rgb 172uy 172uy 166uy
    let colSelBg = Color.rgb 220uy 232uy 245uy
    let colSelBorder = Color.rgb 43uy 108uy 176uy
    let colHoverRow = Color.rgb 240uy 244uy 250uy
    let listX = 10
    let listY = 132
    let listW = st.WinW - 20
    let listH = st.WinH - listY - 108
    c <- addTkSunkenBox c listX listY listW listH colPaneBg false

    // Column header strip
    let hdrH = 22
    c <- addFill c (listX + 2) (listY + 2) (listW - 4) hdrH colHdrBg
    c <- addFill c (listX + 2) (listY + 2 + hdrH) (listW - 4) 1 colRule

    let colSecX = listX + listW - 196
    let colChX = listX + listW - 138
    let colSigX = listX + listW - 92
    c <- addText c st.BoldFonts 11.5 (float (listX + 10)) (float (listY + 17)) colInk "SSID"
    c <- addText c st.BoldFonts 11.5 (float colSecX) (float (listY + 17)) colInk "Security"
    c <- addText c st.BoldFonts 11.5 (float colChX) (float (listY + 17)) colInk "Ch"
    c <- addText c st.BoldFonts 11.5 (float colSigX) (float (listY + 17)) colInk "Signal"

    let rowH = 24
    let bodyY0 = listY + 2 + hdrH + 1
    let maxRows = max 1 ((listH - hdrH - 6) / rowH)
    if st.Networks.Length = 0 then
        let emptyMsg =
            if st.State = WifiMgr.StateScanning then "Scanning for wireless networks..."
            elif st.RadioFailed then "Open Log to check firmware and driver messages."
            elif not st.HasAdapter then "No Wi-Fi adapter present on this machine."
            else "No networks found yet. Click Scan."
        c <- addText c st.RegFonts 12.0 (float (listX + 14)) (float (bodyY0 + 22)) colMuted emptyMsg
    else
        let shown = min maxRows st.Networks.Length
        for i = 0 to shown - 1 do
            let row = st.Networks.[i]
            let ry = bodyY0 + i * rowH
            let hid = HitRowBase + i
            st.ListHits.Add { Id = hid; X = listX + 2; Y = ry; W = listW - 4; H = rowH }
            let selected = st.SelectedIdx = i
            let hovered = st.HoverId = hid
            if selected then
                c <- addFill c (listX + 2) ry (listW - 4) rowH colSelBg
                c <- addFill c (listX + 2) ry (listW - 4) 1 colSelBorder
                c <- addFill c (listX + 2) (ry + rowH - 1) (listW - 4) 1 colSelBorder
            elif hovered then
                c <- addFill c (listX + 2) ry (listW - 4) rowH colHoverRow
            c <- addFill c (listX + 6) (ry + rowH - 1) (listW - 12) 1 (Color.rgb 232uy 232uy 228uy)
            let isCurrent = st.CurSsid.Length > 0 && row.Ssid = st.CurSsid && (st.State = WifiMgr.StateConnected || st.State = WifiMgr.StateOnline)
            let label = if isCurrent then "* " + row.Ssid else row.Ssid
            let tf = if isCurrent || selected then st.BoldFonts else st.RegFonts
            c <- addText c tf 12.0 (float (listX + 10)) (float (ry + 16)) colInk (truncateStr label 30)
            c <- addText c st.RegFonts 11.5 (float colSecX) (float (ry + 16)) colMuted (WifiMgr.secName row.Sec)
            c <- addText c st.RegFonts 11.5 (float colChX) (float (ry + 16)) colMuted ("Ch " + intToDec row.Chan)
            c <- addText c st.RegFonts 11.0 (float colSigX) (float (ry + 16)) colMuted (intToDec row.Rssi + " dBm")
            c <- addSignalBars c (listX + listW - 28) (ry + 5) row.Rssi

    List.rev c

let private renderForm (st: UiState) =
    st.FormHits.Clear()
    let w = st.WinW
    let formY = st.WinH - 100
    let mutable c = addFill [] 0 formY w 60 colWinBg
    let lblW = 46
    let fieldX = 10 + lblW
    let connectW = 92
    let showW = 54
    let ssidFieldW = max 120 (w - fieldX - connectW - 20)
    let passFieldW = max 120 (w - fieldX - showW - connectW - 26)
    let fieldH = 26

    // SSID row
    c <- addText c st.BoldFonts 12.0 12.0 (float (formY + 17)) colInk "SSID:"
    st.FormHits.Add { Id = HitSsidField; X = fieldX; Y = formY; W = ssidFieldW; H = fieldH }
    c <- addTkSunkenBox c fieldX formY ssidFieldW fieldH colPaneBg (st.FocusField = FocusSsid)
    let ssidDisplay = if st.FocusField = FocusSsid then st.SsidInput + "_" else st.SsidInput
    c <- addText c st.RegFonts 12.0 (float (fieldX + 6)) (float (formY + 17)) colInk (truncateStr ssidDisplay 34)
    c <- addTkButton c st.FormHits st.HoverId HitConnect (fieldX + ssidFieldW + 10) formY connectW (fieldH * 2 + 8) st.BoldFonts 12.5 "Connect" true

    // Passphrase row
    let passY = formY + fieldH + 8
    c <- addText c st.BoldFonts 12.0 12.0 (float (passY + 17)) colInk "Pass:"
    st.FormHits.Add { Id = HitPassField; X = fieldX; Y = passY; W = passFieldW; H = fieldH }
    c <- addTkSunkenBox c fieldX passY passFieldW fieldH colPaneBg (st.FocusField = FocusPass)
    let rawPass = if st.ShowPass then st.PassInput else maskPassword st.PassInput
    let passDisplay = if st.FocusField = FocusPass then rawPass + "_" else rawPass
    c <- addText c st.RegFonts 12.0 (float (fieldX + 6)) (float (passY + 17)) colInk (truncateStr passDisplay 32)
    c <- addTkButton c st.FormHits st.HoverId HitShowPass (fieldX + passFieldW + 6) passY showW fieldH st.RegFonts 11.5 (if st.ShowPass then "Hide" else "Show") false

    List.rev c

let private renderFooter (st: UiState) =
    let mutable c = []
    let w = st.WinW
    let statusBarH = 22
    let sbY = st.WinH - statusBarH
    c <- addFill c 0 sbY w 1 (Color.rgb 122uy 122uy 122uy)
    c <- addFill c 0 (sbY + 1) w (statusBarH - 1) colWinBg
    let leftStatus =
        if st.RadioFailed then "Adapter: Wi-Fi unavailable"
        elif st.HasAdapter then "Adapter: Wi-Fi"
        else "Adapter: Wired only"
    c <- addText c st.RegFonts 11.0 10.0 (float (sbY + 15)) colMuted leftStatus
    c <- addText c st.RegFonts 11.0 (float (w - 76)) (float (sbY + 15)) colMuted "Tab/Enter"

    List.rev c

// Retain the raster, but not any shared buffer handle or pointer. A slot can
// be one or more frames behind even when this frame has very little damage.
let private bandTop h band =
    if band = Card then 0
    elif band = Toolbar then 94
    elif band = Networks then 132
    elif band = Form then h - 108
    else h - 22

let private bandBottom h band =
    if band = Footer then h else bandTop h (band <<< 1)

let private present (surface: RawSurface.Client) (st: UiState) : bool =
    let started = nowUs ()
    let mask = st.Dirty
    if mask <> 0 then
        if mask &&& Card <> 0 then st.Raster.Submit (renderCard st)
        if mask &&& Toolbar <> 0 then st.Raster.Submit (renderToolbar st)
        if mask &&& Networks <> 0 then st.Raster.Submit (renderNetworks st)
        if mask &&& Form <> 0 then st.Raster.Submit (renderForm st)
        if mask &&& Footer <> 0 then st.Raster.Submit (renderFooter st)
        st.Dirty <- 0
        st.Pending <- st.Pending ||| mask
        for i = 0 to st.Repairs.Length - 1 do st.Repairs.[i] <- st.Repairs.[i] ||| mask
    let mutable top = st.WinH
    let mutable bottom = 0
    let mutable band = Card
    while band <= Footer do
        if st.Pending &&& band <> 0 then
            top <- min top (bandTop st.WinH band)
            bottom <- bandBottom st.WinH band
        band <- band <<< 1
    let submitted = nowUs ()
    let ok =
        RawSurface.presentDamageWith surface (struct (0, top, st.WinW, bottom - top)) (fun slot handle length ->
            let fb = st.Raster.Finish ()
            let mutable copied = length >= st.WinW * st.WinH * 4
            let mutable bit = Card
            while copied && bit <= Footer do
                if st.Repairs.[slot] &&& bit <> 0 then
                    let first = bandTop st.WinH bit * st.WinW
                    let stop = bandBottom st.WinH bit * st.WinW
                    copied <- RawSurface.copyPixelRange handle fb.Px first (stop - first)
                bit <- bit <<< 1
            if copied then st.Repairs.[slot] <- 0
            copied)
    let finished = nowUs ()
    if finished - started >= 33000L<us> then
        putS "[NETWORK-APP] slow us paint="; putd (int (submitted - started))
        putS " copy+present="; putd (int (finished - submitted)); nl ()
    if ok then st.Pending <- 0
    ok

let private triggerConnect (st: UiState) =
    if st.SsidInput.Length = 0 then
        st.StatusMsg <- "Enter or select an SSID first"
        dirty st Card
    else
        WifiMgr.requestConnect st.SsidInput st.PassInput

let private run (gpuPort: GpuPort, fontPack: FrozenBuf, ww: int, hh: int, logs: AppManager.Client) =
    bufCapStrict ()
    let safeW = max 420 ww
    let safeH = max 340 hh
    let regFonts, boldFonts = loadFonts fontPack
    match RawSurface.openClient gpuPort safeW safeH with
    | None ->
        putS "[NETWORK-APP] FAIL openClient\n"
    | Some surface ->
        let st =
            { WinW = safeW
              WinH = safeH
              RegFonts = regFonts
              BoldFonts = boldFonts
              Raster = Raster.create ()
              ToolHits = ResizeArray<HitBox>()
              ListHits = ResizeArray<HitBox>()
              FormHits = ResizeArray<HitBox>()
              HoverId = HitNone
              LastWifiGen = -1
              LastScanGen = -1
              State = WifiMgr.StateNoAdapter
              HasAdapter = false
              RadioFailed = false
              CurSsid = ""
              Ip = 0
              Gw = 0
              Prefix = 0
              StatusMsg = ""
              Networks = [||]
              SelectedIdx = -1
              SsidInput = ""
              PassInput = ""
              ShowPass = false
              FocusField = FocusSsid
              Dirty = All
              Pending = 0
              Repairs = Array.create RawSurface.slotCount All }
        let mutable ring = WifiMgr.subscribe ()
        syncFromWifiMgr st
        st.Raster.Init safeW safeH
        st.Raster.Submit [ Clear colWinBg ]

        let mutable pointerX = 0
        let mutable pointerY = 0
        let mutable running = true
        let handleInput (ev: RawSurface.RawInput) =
            match ev.Scalar with
            | -1 | 0x06000000 -> running <- false
            | s when (s >>> 24) = 0x02 ->
                pointerX <- s &&& 0xFFF
                pointerY <- (s >>> 12) &&& 0xFFF
                let hit = hitTest st pointerX pointerY
                let newHover =
                    if hit = HitPassField || hit = HitSsidField || hit = HitRowBase + st.SelectedIdx then HitNone
                    else hit
                if newHover <> st.HoverId then
                    dirty st (hitRegion st.HoverId ||| hitRegion newHover)
                    st.HoverId <- newHover
            | BtnLeftDown ->
                let hid = hitTest st pointerX pointerY
                if hid = HitScan then WifiMgr.requestScan ()
                elif hid = HitDhcp then WifiMgr.requestDhcp ()
                elif hid = HitDisconnect then WifiMgr.requestDisconnect ()
                elif hid = HitLog then
                    if not (AppManager.queueActivate logs "logs" WifiLogArg) then
                        st.StatusMsg <- "Unable to open Logs. Try again."
                        dirty st Card
                elif hid = HitConnect then
                    triggerConnect st
                elif hid = HitShowPass then
                    st.ShowPass <- not st.ShowPass
                    dirty st Form
                elif hid = HitSsidField then
                    st.FocusField <- FocusSsid
                    dirty st Form
                elif hid = HitPassField then
                    st.FocusField <- FocusPass
                    dirty st Form
                elif hid >= HitRowBase then
                    let idx = hid - HitRowBase
                    if idx >= 0 && idx < st.Networks.Length then
                        st.SelectedIdx <- idx
                        st.SsidInput <- st.Networks.[idx].Ssid
                        st.FocusField <- if st.Networks.[idx].Sec = wfSecOpen then FocusSsid else FocusPass
                        dirty st (Networks ||| Form)
            | key when key >>> 16 = 0x101 ->
                let code = key &&& 0xFFFF
                let shift = (ev.Mods &&& 0x22) <> 0
                match code with
                | 1 -> // Esc
                    st.FocusField <- FocusNone
                    dirty st Form
                | 15 -> // Tab
                    st.FocusField <- if st.FocusField = FocusSsid then FocusPass else FocusSsid
                    dirty st Form
                | 28 -> // Enter
                    triggerConnect st
                | 14 -> // Backspace
                    if st.FocusField = FocusSsid && st.SsidInput.Length > 0 then
                        st.SsidInput <- st.SsidInput.Substring(0, st.SsidInput.Length - 1)
                        dirty st Form
                    elif st.FocusField = FocusPass && st.PassInput.Length > 0 then
                        st.PassInput <- st.PassInput.Substring(0, st.PassInput.Length - 1)
                        dirty st Form
                | _ ->
                    match evdevToAscii code shift with
                    | Some ch ->
                        if st.FocusField = FocusSsid && st.SsidInput.Length < MaxSsid then
                            st.SsidInput <- st.SsidInput + string ch
                            dirty st Form
                        elif st.FocusField = FocusPass && st.PassInput.Length < MaxPass then
                            st.PassInput <- st.PassInput + string ch
                            dirty st Form
                    | None -> ()
            | _ -> ()

        RawSurface.takeInitialFocus surface |> ignore
        let input = RawSurface.inputEvent surface (fun ev ->
            handleInput ev
            2)
        let mutable events = Choose(input, WifiMgr.changeEvent ring)
        let mutable announced = false
        while running do
            let mutable ready = events
            if st.Dirty <> 0 || st.Pending <> 0 then
                let buffers = bufGeneration ()
                let messages = msgGeneration ()
                if present surface st then
                    if not announced then
                        putS "[NETWORK-APP] ready "; putd safeW; putS "x"; putd safeH; nl ()
                        announced <- true
                else
                    ready <- Choose(RawSurface.inputReady surface,
                                    Choose(WifiMgr.changeEvent ring, Choose(BuffersChanged buffers, MessagesChanged messages)))
            if running then
                let selected = syncUntil ready deadlineNever
                if st.Pending <> 0 then handleInput (RawSurface.tryPoll surface)
                if ring = 0 && (selected = 2 || st.Pending <> 0) then
                    ring <- WifiMgr.subscribe ()
                    events <- Choose(input, WifiMgr.changeEvent ring)
                    syncFromWifiMgr st
                elif WifiMgr.getGen () <> st.LastWifiGen then syncFromWifiMgr st

        WifiMgr.unsubscribe ring
        RawSurface.retire surface
        putS "[NETWORK-APP] closed\n"
    AppManager.closeClient logs

let start (gpuPort: GpuPort) (fontPack: FrozenBuf) (w: int) (h: int) (logs: AppManager.Client) : ProcIdentity =
    let abort child =
        endpointAbort child
        if fontPack <> noFrozenBuf then bufFrozenReclaim fontPack child
    let id =
        spawnWithWiring "network-app" -1 (heapSize 16777216L<bytes>) 524288L<bytes>
            (fun child ->
                let boundGpu = gpuMovePort gpuPort child
                if not (gpuPortAvailable boundGpu) then None
                elif fontPack <> noFrozenBuf && not (bufFrozenShare fontPack child) then None
                else Some (boundGpu, fontPack, w, h, AppManager.moveClient logs child))
            run abort
    if int64 id = 0L then
        gpuClosePort gpuPort
        AppManager.closeClient logs
        putS "[NETWORK-APP] FAIL spawn\n"
    id
