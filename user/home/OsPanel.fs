module OsPanel

// Crisp wm2-styled OS panel for the root physical compositor.
// Provides an Apps launcher dropdown (Browser, SSH Terminal, Record Screen),
// clickable open-window tabs, a live Track E screen-recording toggle, and a
// UTC clock + free memory readout. Zero ambient state: the compositor owns
// its instance and passes explicit wallClock / recorder / launcher grants.

open Rbt.Renderer
open Rbt.Renderer.Types

[<Literal>]
let height = 28

[<Literal>]
let private appsBtnX = 6
[<Literal>]
let private appsBtnW = 68
[<Literal>]
let private menuX = 6
[<Literal>]
let private menuY = 28
[<Literal>]
let private menuW = 204
[<Literal>]
let private menuItemH = 26
[<Literal>]
let private netBtnW = 124
[<Literal>]
let private crashBtnW = 164
[<Literal>]
let private recBtnW = 84
[<Literal>]
let private rightInfoW = 152

type WindowTab = { Sid: int; Title: string; Focused: bool }

type Action =
    | NoAction
    | FocusWindow of int
    | LaunchApp of int
    | ToggleRecord
    | OpenNetwork
    | ViewCrash

type State =
    { mutable Width: int
      mutable Height: int
      ClockOffsetMs: int64
      Fonts: Text.FontData list
      FontSize: float
      BoldFonts: Text.FontData list
      RecTrigger: int
      mutable Items: (string * string)[]
      mutable MenuOpen: bool
      mutable HoverId: int     // 0=none, 1=Apps, 2=Rec, 3=Network, 4=Crash, 10..=menu items, 100+sid=tab
      mutable CrashNotice: bool
      mutable Recording: bool
      mutable RecFramesHint: int
      mutable Windows: WindowTab[]
      mutable ClockMinute: int
      mutable FreeMb: int
      mutable LastSampleMs: int64
      mutable LastWifiGen: int
      mutable Dirty: bool
      mutable BarFrame: Framebuffer option
      mutable MenuFrame: Framebuffer option
      mutable Raster: Backend }

let private format2 (n: int) =
    let v = if n < 0 then 0 elif n > 99 then 99 else n
    let d0 = char (48 + v / 10)
    let d1 = char (48 + v % 10)
    string d0 + string d1

let private formatClock (offsetMs: int64) (nowMsVal: int64) =
    let ms = offsetMs + nowMsVal
    let secTotal = if ms < 0L then 0L else ms / 1000L
    let secDay = int (secTotal % 86400L)
    let hh = secDay / 3600
    let mm = (secDay % 3600) / 60
    struct (hh * 60 + mm, format2 hh + ":" + format2 mm)

let create width height (clockOffsetMs: int64) (uiFonts: DesktopHost.UiFonts option) recTrigger (items: (string * string)[]) =
    let reg, bold, sz =
        match uiFonts with
        | Some f -> [ f.Regular; f.Bold ], [ f.Bold; f.Regular ], 12.0
        | None ->
            let r = NotoSans.regular ()
            let b = NotoSans.bold ()
            [ r; b ], [ b; r ], 12.0
    let now = int64 (nowMs ())
    let struct (minute, _) = formatClock clockOffsetMs now
    { Width = width
      Height = height
      ClockOffsetMs = clockOffsetMs
      Fonts = reg
      FontSize = sz
      BoldFonts = bold
      RecTrigger = recTrigger
      Items = items
      MenuOpen = false
      HoverId = 0
      CrashNotice = false
      Recording = false
      RecFramesHint = 0
      Windows = [||]
      ClockMinute = minute
      FreeMb = (pageFreeCount () * 4) / 1024
      LastSampleMs = now
      LastWifiGen = WifiMgr.getGen ()
      Dirty = true
      BarFrame = None
      MenuFrame = None
      Raster = Raster.create () }

let private recBtnX (s: State) = s.Width - rightInfoW - recBtnW - 8
let private netBtnX (s: State) = recBtnX s - netBtnW - 6
let private tabsX0 = appsBtnX + appsBtnW + 10
let private crashBtnX (s: State) = netBtnX s - crashBtnW - 6
let private tabsX1 (s: State) = (if s.CrashNotice then crashBtnX s else netBtnX s) - 10
let private menuItemCount (s: State) = s.Items.Length + (if s.RecTrigger <> 0 then 1 else 0)
let private menuH (s: State) = menuItemCount s * menuItemH + 6

let popupBounds (s: State) =
    if s.MenuOpen then struct (menuX + menuW, menuY + menuH s)
    else struct (0, 0)

let private tabWidth (s: State) =
    let n = s.Windows.Length
    if n <= 0 then 0
    else
        let avail = max 0 (tabsX1 s - tabsX0)
        min 170 (max 64 ((avail - (n - 1) * 4) / n))

let private emitText (fonts: Text.FontData list) (size: float) (x: float) (baselineY: float) (color: Color) (text: string) =
    if text.Length = 0 then []
    else
        let runs = Text.layoutWithFallback fonts size text
        [ DrawGlyphs(vec2 x baselineY, runs, Solid color) ]

let private drawButton cmds x y w h bg border fg fonts size (text: string) =
    let borderRect = rect (float x) (float y) (float w) (float h)
    let innerRect = rect (float (x + 1)) (float (y + 1)) (float (w - 2)) (float (h - 2))
    let tw =
        match fonts with
        | f :: _ -> min (float (w - 8)) (Text.measureWidth f size text)
        | [] -> float (min (w - 10) (text.Length * 7))
    let tx = float x + max 4.0 ((float w - tw) * 0.5)
    cmds
    @ [ FillRect(borderRect, border)
        FillRect(innerRect, bg) ]
    @ emitText fonts size tx (float y + 15.0) fg text

let private truncateTitle (s: string) maxChars =
    if s.Length <= maxChars then s
    elif maxChars <= 3 then s.Substring(0, max 0 maxChars)
    else s.Substring(0, maxChars - 2) + ".."

let private renderBar (s: State) : Framebuffer =
    let w = max 1 s.Width
    let h = height
    // Crisp wm2-aligned palette
    let colBarBg = Color.rgb 214uy 214uy 208uy
    let colBorder = Color.rgb 20uy 20uy 20uy
    let colHi = Color.rgb 248uy 248uy 244uy
    let colBtn = Color.rgb 228uy 228uy 222uy
    let colBtnHover = Color.rgb 242uy 242uy 236uy
    let colBtnActive = Color.rgb 255uy 255uy 255uy
    let colTabIdle = Color.rgb 198uy 198uy 192uy
    let colText = Color.rgb 16uy 16uy 16uy
    let colRecIdle = Color.rgb 168uy 40uy 40uy
    let colRecActiveBg = Color.rgb 192uy 36uy 36uy
    let colRecActiveFg = Color.rgb 255uy 255uy 255uy
    let colMuted = Color.rgb 88uy 88uy 82uy

    let mutable cmds =
        [ Clear colBarBg
          FillRect(rect 0.0 0.0 (float w) 1.0, colHi)
          FillRect(rect 0.0 (float (h - 1)) (float w) 1.0, colBorder) ]

    // 1. Apps launcher button
    let appsBg =
        if s.MenuOpen then colBtnActive
        elif s.HoverId = 1 then colBtnHover
        else colBtn
    cmds <- drawButton cmds appsBtnX 3 appsBtnW (h - 7) appsBg colBorder colText s.BoldFonts s.FontSize "Apps v"

    // 2. Window strip tabs
    let tw = tabWidth s
    if tw > 0 then
        for i = 0 to s.Windows.Length - 1 do
            let tab = s.Windows.[i]
            let tx = tabsX0 + i * (tw + 4)
            if tx + tw <= tabsX1 s then
                let bg =
                    if tab.Focused then colBtnActive
                    elif s.HoverId = 100 + tab.Sid then colBtnHover
                    else colTabIdle
                let label = truncateTitle tab.Title (max 4 ((tw - 14) / 7))
                cmds <- cmds @ [ FillRect(rect (float tx) 3.0 (float tw) (float (h - 7)), colBorder)
                                 FillRect(rect (float (tx + 1)) 4.0 (float (tw - 2)) (float (h - 9)), bg) ]
                if tab.Focused then
                    cmds <- cmds @ [ FillRect(rect (float (tx + 1)) 4.0 (float (tw - 2)) 2.0, Color.rgb 56uy 88uy 136uy) ]
                let f = if tab.Focused then s.BoldFonts else s.Fonts
                cmds <- cmds @ emitText f s.FontSize (float (tx + 8)) 18.0 colText label

    if s.CrashNotice then
        let bg = if s.HoverId = 4 then Color.rgb 255uy 232uy 176uy else Color.rgb 250uy 209uy 132uy
        cmds <- drawButton cmds (crashBtnX s) 3 crashBtnW (h - 7) bg colBorder colText s.BoldFonts s.FontSize "Previous crash: View logs"

    // 2.5. Wi-Fi / Network pill button
    let nx = netBtnX s
    let netBg = if s.HoverId = 3 then colBtnHover else colBtn
    let wfState = WifiMgr.getState ()
    let wfIp = WifiMgr.getIp ()
    let netDotCol =
        if wfState = WifiMgr.StateOnline || wfState = WifiMgr.StateConnected || wfIp <> 0 then
            Color.rgb 36uy 156uy 68uy
        elif wfState = WifiMgr.StateScanning || wfState = WifiMgr.StateConnecting then
            Color.rgb 210uy 138uy 20uy
        else
            Color.rgb 130uy 130uy 124uy
    let netLabel = truncateTitle (WifiMgr.formatTopBarLabel ()) 15
    cmds <-
        cmds
        @ [ FillRect(rect (float nx) 3.0 (float netBtnW) (float (h - 7)), colBorder)
            FillRect(rect (float (nx + 1)) 4.0 (float (netBtnW - 2)) (float (h - 9)), netBg)
            FillRect(rect (float (nx + 7)) 10.0 7.0 7.0, netDotCol) ]
        @ emitText s.Fonts s.FontSize (float (nx + 18)) 18.0 colText netLabel

    // 3. Record Screen button
    let rx = recBtnX s
    let recArmed = s.RecTrigger <> 0
    let recBg, recFg, recLabel =
        if s.Recording then colRecActiveBg, colRecActiveFg, "■ REC"
        elif s.HoverId = 2 then colBtnHover, (if recArmed then colRecIdle else colMuted), (if recArmed then "● Rec" else "○ Rec")
        else colBtn, (if recArmed then colRecIdle else colMuted), (if recArmed then "● Rec" else "○ Rec")
    cmds <- drawButton cmds rx 3 recBtnW (h - 7) recBg colBorder recFg s.BoldFonts s.FontSize recLabel

    // 4. Free RAM + UTC clock
    let struct (_, clockStr) = formatClock s.ClockOffsetMs (int64 (nowMs ()))
    let ramStr = string s.FreeMb + " MB"
    let infoX = float (s.Width - rightInfoW)
    cmds <- cmds @ [ FillRect(rect (infoX - 2.0) 5.0 1.0 (float (h - 11)), Color.rgb 150uy 150uy 144uy) ]
    cmds <- cmds @ emitText s.Fonts s.FontSize (infoX + 8.0) 18.0 colMuted ramStr
    cmds <- cmds @ emitText s.BoldFonts s.FontSize (float (s.Width - 50)) 18.0 colText clockStr

    s.Raster.Init w h
    s.Raster.Submit cmds
    s.Raster.Finish ()

let private renderMenu (s: State) : Framebuffer =
    let w = menuW
    let h = menuH s
    let colBg = Color.rgb 236uy 236uy 230uy
    let colBorder = Color.rgb 20uy 20uy 20uy
    let colHover = Color.rgb 48uy 82uy 128uy
    let colText = Color.rgb 16uy 16uy 16uy
    let colHoverText = Color.rgb 255uy 255uy 255uy
    let colSub = Color.rgb 96uy 96uy 90uy
    let count = menuItemCount s
    let mutable cmds =
        [ Clear colBorder
          FillRect(rect 1.0 1.0 (float (w - 2)) (float (h - 2)), colBg) ]
    for i = 0 to count - 1 do
        let (label, tag) =
            if i < s.Items.Length then s.Items.[i]
            else ((if s.Recording then "Stop Recording" else "Record Screen"), "MP4")
        let hid = 10 + i
        let iy = 3 + i * menuItemH
        let hovered = s.HoverId = hid
        if hovered then
            cmds <- cmds @ [ FillRect(rect 3.0 (float iy) (float (w - 6)) (float menuItemH), colHover) ]
        let fg = if hovered then colHoverText else colText
        let tfg = if hovered then Color.rgb 210uy 225uy 245uy else colSub
        cmds <- cmds @ emitText s.BoldFonts s.FontSize 12.0 (float (iy + 17)) fg label
        cmds <- cmds @ emitText s.Fonts s.FontSize (float (w - 52)) (float (iy + 17)) tfg tag
    s.Raster.Init w h
    s.Raster.Submit cmds
    s.Raster.Finish ()

let ensureFrames (s: State) =
    if s.Dirty || s.BarFrame.IsNone then
        s.BarFrame <- Some (renderBar s)
        s.MenuFrame <- if s.MenuOpen then Some (renderMenu s) else None
        s.Dirty <- false

let setItems (s: State) (items: (string * string)[]) =
    s.Items <- items
    s.Dirty <- true

let setSize (s: State) width height =
    if s.Width <> width || s.Height <> height then
        s.Width <- width
        s.Height <- height
        s.Dirty <- true

let updateWindows (s: State) (windows: WindowTab[]) =
    let mutable same = windows.Length = s.Windows.Length
    if same then
        for i = 0 to windows.Length - 1 do
            let a = s.Windows.[i]
            let b = windows.[i]
            if a.Sid <> b.Sid || a.Focused <> b.Focused || a.Title <> b.Title then same <- false
    if not same then
        s.Windows <- windows
        s.Dirty <- true

let tick (s: State) : bool =
    let mutable changed = false
    let wg = WifiMgr.getGen ()
    if wg <> s.LastWifiGen then
        s.LastWifiGen <- wg
        s.Dirty <- true
        changed <- true
    let now = int64 (nowMs ())
    if now - s.LastSampleMs >= 1000L then
        s.LastSampleMs <- now
        let struct (minute, _) = formatClock s.ClockOffsetMs now
        let freeMb = (pageFreeCount () * 4) / 1024
        if minute <> s.ClockMinute || freeMb <> s.FreeMb then
            s.ClockMinute <- minute
            s.FreeMb <- freeMb
            s.Dirty <- true
            changed <- true
    changed

let setRecording (s: State) recording =
    if s.Recording <> recording then
        s.Recording <- recording
        s.Dirty <- true

let inBar (_s: State) y = y >= 0 && y < height

let inMenu (s: State) x y =
    s.MenuOpen && x >= menuX && x < menuX + menuW && y >= menuY && y < menuY + menuH s

let captures (s: State) x y = inBar s y || inMenu s x y

let private hitTest (s: State) x y =
    if inMenu s x y then
        let idx = (y - menuY - 3) / menuItemH
        if idx >= 0 && idx < menuItemCount s then 10 + idx else 0
    elif inBar s y then
        if x >= appsBtnX && x < appsBtnX + appsBtnW && y >= 3 && y < height - 4 then 1
        else
            let rx = recBtnX s
            let nx = netBtnX s
            if x >= rx && x < rx + recBtnW && y >= 3 && y < height - 4 then 2
            elif x >= nx && x < nx + netBtnW && y >= 3 && y < height - 4 then 3
            elif s.CrashNotice && x >= crashBtnX s && x < crashBtnX s + crashBtnW && y >= 3 && y < height - 4 then 4
            else
                let tw = tabWidth s
                let mutable found = 0
                if tw > 0 then
                    for i = 0 to s.Windows.Length - 1 do
                        let tx = tabsX0 + i * (tw + 4)
                        if tx + tw <= tabsX1 s && x >= tx && x < tx + tw && y >= 3 && y < height - 4 then
                            found <- 100 + s.Windows.[i].Sid
                found
    else 0

let move (s: State) x y : bool =
    let hid = hitTest s x y
    if hid <> s.HoverId then
        s.HoverId <- hid
        s.Dirty <- true
        true
    else false

let dismiss (s: State) : bool =
    if s.MenuOpen then
        s.MenuOpen <- false
        s.HoverId <- 0
        s.Dirty <- true
        true
    else false

let button (s: State) x y down : Action =
    if not down then NoAction
    else
        let hid = hitTest s x y
        match hid with
        | 1 ->
            s.MenuOpen <- not s.MenuOpen
            s.Dirty <- true
            NoAction
        | 2 ->
            s.MenuOpen <- false
            s.Dirty <- true
            ToggleRecord
        | 3 ->
            s.MenuOpen <- false
            s.Dirty <- true
            OpenNetwork
        | 4 ->
            s.MenuOpen <- false
            s.Dirty <- true
            ViewCrash
        | h when h >= 10 && h < 10 + s.Items.Length ->
            s.MenuOpen <- false
            s.Dirty <- true
            LaunchApp (h - 10)
        | h when s.RecTrigger <> 0 && h = 10 + s.Items.Length ->
            s.MenuOpen <- false
            s.Dirty <- true
            ToggleRecord
        | h when h >= 100 ->
            s.MenuOpen <- false
            s.Dirty <- true
            FocusWindow (h - 100)
        | _ ->
            if s.MenuOpen then
                s.MenuOpen <- false
                s.Dirty <- true
            NoAction

let blit (s: State) (target: int64) stride bx0 by0 bx1 by1 =
    ensureFrames s
    match s.BarFrame with
    | Some fb -> Overlay.blit target stride bx0 by0 bx1 by1 0 0 fb
    | None -> ()
    if s.MenuOpen then
        match s.MenuFrame with
        | Some fb -> Overlay.blit target stride bx0 by0 bx1 by1 menuX menuY fb
        | None -> ()
