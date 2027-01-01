module OsPanel

// Desktop panel for the root physical compositor.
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
let private appsMenuX = 6
[<Literal>]
let private menuY = 28
[<Literal>]
let private menuW = 204
[<Literal>]
let private menuItemH = 26
[<Literal>]
let private netBtnW = 124
[<Literal>]
let private sourceBtnW = 88
[<Literal>]
let private crashBtnW = 164
[<Literal>]
let private recBtnW = 84
[<Literal>]
let private powerBtnW = 54
[<Literal>]
let private powerMenuW = 168
[<Literal>]
let private powerHitId = -2
[<Literal>]
let private rightInfoW = 152

type WindowTab = { Sid: int; Title: string; Focused: bool }

type PowerAction = PowerRestart | PowerShutdown

type Menu = Closed | Applications | InputSources | Updates | Appearance | Power

type Action =
    | NoAction
    | FocusWindow of int
    | SelectSource of int
    | LaunchApp of int
    | ToggleRecord
    | OpenNetwork
    | ViewCrash
    | SwitchWorkspace of int   // zero-based, 0..3
    | PowerCommand of PowerAction

/// Frosted wallpaper behind one Prism surface, valid for this position and backdrop.
type GlassTile =
    { ScreenX: int
      ScreenY: int
      Backdrop: int
      Frost: Framebuffer }

/// Prism bar geometry in screen pixels. Painting and hit testing share it.
/// A control with zero width is hidden: it is neither painted nor clickable.
type PrismBar =
    { TextSize: float          // compact bars keep the smaller classic size
      HasCrash: bool           // the notice is pending, even if its button is hidden
      PowerX: int
      PowerW: int
      ClockX: int              // -1 when there is no room
      RamX: int                // -1 when there is no room
      RecX: int
      RecW: int
      RecLabel: string
      NetX: int
      NetW: int
      NetLabel: string
      SourceX: int
      SourceW: int
      SourceText: string
      CrashX: int
      CrashW: int
      CrashLabel: string
      TabX: int
      TabW: int
      TabFirst: int
      TabCount: int }

type State =
    { mutable Width: int
      mutable Height: int
      ClockOffsetMs: int64
      Fonts: Text.FontData list
      FontSize: float
      BoldFonts: Text.FontData list
      RecTrigger: int
      mutable Items: (string * string)[]
      mutable Menu: Menu
      mutable Page: int        // Apps menu page; nonzero only when it overflows
      // Present only on an enrolled root desktop; adds the last Apps entry.
      mutable UpdatePanel: SystemUpdates.Panel option
      mutable Source: int
      mutable HoverId: int     // 0=none, 1=Apps, 2=Rec, 3=Network, 4=Crash, 5=Input, 6..9=Prism workspaces, 10..99=visible menu rows, 100+sid=tab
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
      mutable Raster: Backend
      mutable Look: Composit.Shell.Theme.Appearance // what the cached frames were painted for
      mutable AppearanceRow: int
      // A press on the appearance popup may move or close it; its release is still ours.
      mutable PressHeld: bool
      mutable HeldKeys: int list // presses consumed here; their repeats and releases are too
      // Floating panels only from here on.
      mutable Launcher: Composit.Shell.PanelCore.State
      mutable SourceRow: int   // highlighted input source
      mutable PowerEnabled: bool
      mutable PowerRow: int    // 0=Restart, 1=Shut Down
      mutable Workspace: int
      mutable ReducedMotion: bool
      Pager: Composit.Motion.Axis // indicator offset in pixels from the first slot
      mutable PagerActive: bool
      mutable PagerMs: int64
      mutable BarDirty: bool   // repaint the bar but not an open menu
      mutable Layout: PrismBar option
      mutable BarGlass: GlassTile option
      mutable MenuGlass: GlassTile option }

let private panelTheme () : Composit.Shell.Theme.Theme =
    (Composit.Shell.Theme.currentAppearance ()).Panel

/// Prism, Sumi and Solstice share the floating panel; other themes use the classic bar.
let private isFloating () : bool =
    let theme = panelTheme ()
    Composit.Shell.Theme.isShowcase theme

/// Pixels kept clear of windows at the top of the screen.
let reservedTop (_s: State) : int =
    if isFloating () then Composit.Shell.PanelCore.prismTop else height

// Row of the trusted System Updates entry. It is matched by position, never by
// title, so a catalog item of the same name cannot open it.
let private updatesRow (s: State) = s.Items.Length + (if s.RecTrigger <> 0 then 1 else 0)

// Appearance is always the last entry, and like updates is matched by position.
let private appearanceRow (s: State) = updatesRow s + (if s.UpdatePanel.IsSome then 1 else 0)

/// Label and tag of one Apps entry, by absolute index.
let private appEntry (s: State) i =
    if i < s.Items.Length then s.Items.[i]
    elif s.UpdatePanel.IsSome && i = updatesRow s then ("System Updates", "OS")
    elif i = appearanceRow s then ("Appearance", "OS")
    elif not s.Recording then ("Record Screen", "MP4")
    // Choosing the entry does not stop a capture, so floating panels only report it.
    else ((if isFloating () then "Recording Active" else "Stop Recording"), "MP4")

/// Rebuild the searchable names. An open launcher keeps its query.
let private rebuildLauncher (s: State) =
    let old = s.Launcher
    let total = appearanceRow s + 1
    let next = Composit.Shell.PanelCore.create (Array.init total (fun i -> fst (appEntry s i)))
    if old.Open then
        Composit.Shell.PanelCore.show next
        if old.Query.Length > 0 then
            // Backspacing over one extra character refilters the old query.
            next.Query <- old.Query + " "
            Composit.Shell.PanelCore.key next 14 |> ignore
    s.Launcher <- next

let private sameLook (a: Composit.Shell.Theme.Appearance) (b: Composit.Shell.Theme.Appearance) =
    a.Base.Name = b.Base.Name && a.Panel.Name = b.Panel.Name
    && a.Decoration.Name = b.Decoration.Name && a.Wallpaper.Name = b.Wallpaper.Name
    && a.Motion = b.Motion && a.Tiling = b.Tiling && a.Gap = b.Gap

/// Drop everything painted or measured for an older appearance. An open popup
/// stays open with its selection. True when the appearance had changed.
let private syncAppearance (s: State) : bool =
    let next = Composit.Shell.Theme.currentAppearance ()
    if sameLook s.Look next then false
    else
        // Hover ids name different controls in the classic and floating bars.
        if s.Look.Panel.Name <> next.Panel.Name then s.HoverId <- 0
        s.Look <- next
        s.Layout <- None
        s.BarGlass <- None
        s.MenuGlass <- None
        s.BarFrame <- None
        s.MenuFrame <- None
        // Some entry labels depend on the panel style; the results do not.
        let selected = s.Launcher.Selected
        rebuildLauncher s
        s.Launcher.Selected <- selected
        s.Dirty <- true
        true

/// Pager motion is off when either the host or the appearance says so.
let private pagerStill (s: State) =
    s.ReducedMotion || not (Composit.Shell.Theme.currentAppearance ()).Motion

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
        | Some f ->
            let b = [ f.Bold; f.Regular ]
            let wApps = int (ceil (Text.measureWidthWithFallback b 13.0 "Apps"))
            putS "[OS-PANEL] uiFonts=Some wApps="; putd wApps; nl ()
            if wApps > 0 then [ f.Regular; f.Bold ], b, 12.0
            else
                putS "[OS-PANEL] fallback=NotoSans\n"
                let r = NotoSans.regular ()
                let bn = NotoSans.bold ()
                [ r; bn ], [ bn; r ], 12.0
        | None ->
            putS "[OS-PANEL] uiFonts=None fallback=NotoSans\n"
            let r = NotoSans.regular ()
            let b = NotoSans.bold ()
            [ r; b ], [ b; r ], 12.0
    let now = int64 (nowMs ())
    let struct (minute, _) = formatClock clockOffsetMs now
    let state =
        { Width = width
          Height = height
          ClockOffsetMs = clockOffsetMs
          Fonts = reg
          FontSize = sz
          BoldFonts = bold
          RecTrigger = recTrigger
          Items = items
          Menu = Closed
          Page = 0
          UpdatePanel = None
          Source = 0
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
          Raster = Raster.create ()
          Look = Composit.Shell.Theme.currentAppearance ()
          AppearanceRow = 0
          PressHeld = false
          HeldKeys = []
          Launcher = Composit.Shell.PanelCore.create [||]
          SourceRow = 0
          PowerEnabled = false
          PowerRow = 0
          Workspace = 0
          ReducedMotion = false
          Pager = Composit.Motion.axis 0.0
          PagerActive = false
          PagerMs = now
          BarDirty = false
          Layout = None
          BarGlass = None
          MenuGlass = None }
    rebuildLauncher state
    state

let private powerBtnX (s: State) = s.Width - powerBtnW - 6
let private rightEdgeX (s: State) = if s.PowerEnabled then powerBtnX s - 4 else s.Width
let private recBtnX (s: State) = rightEdgeX s - rightInfoW - recBtnW - 8
let private netBtnX (s: State) = recBtnX s - netBtnW - 6
[<Literal>]
let private tabsX0 = 84
let private sourceBtnX (s: State) = netBtnX s - sourceBtnW - 6
let private crashBtnX (s: State) = sourceBtnX s - crashBtnW - 6
let private tabsX1 (s: State) = (if s.CrashNotice then crashBtnX s else sourceBtnX s) - 10
let private powerLabel row = if row = 0 then "Restart" else "Shut Down"
let private sourceLabel id =
    match id with
    | 1 -> "Chinese SC"
    | 2 -> "Chinese TC"
    | 3 -> "Japanese"
    | 4 -> "Russian"
    | _ -> "English US"

let private sourceName id =
    match id with
    | 1 -> "Chinese (Simplified)"
    | 2 -> "Chinese (Traditional)"
    | 3 -> "Japanese"
    | 4 -> "Russian"
    | _ -> "English (US)"

// ── Prism geometry ───────────────────────────────────────

[<Literal>]
let private prismAppsX = 16
[<Literal>]
let private prismAppsW = 64       // centred on x 48
[<Literal>]
let private prismCtlPad = 4       // control inset from the panel's top and bottom
[<Literal>]
let private prismCtlH = 32
[<Literal>]
let private prismTabGap = 4
[<Literal>]
let private prismRowH = 34
[<Literal>]
let private prismRowsTop = 56     // below the search field
[<Literal>]
let private prismPad = 10
[<Literal>]
let private prismFooterH = 30
[<Literal>]
let private prismMaxRows = 10
[<Literal>]
let private prismSourceW = 236
[<Literal>]
let private prismNavHit = 99

let private sourceCode id =
    match id with
    | 1 -> "SC"
    | 2 -> "TC"
    | 3 -> "JA"
    | 4 -> "RU"
    | _ -> "EN"

/// Measured over the same fallback list that emitText paints with.
let private textWidth (fonts: Text.FontData list) (size: float) (text: string) : int =
    match fonts with
    | [] -> text.Length * 7
    | _ -> int (ceil (Text.measureWidthWithFallback fonts size text))

/// True when index i falls between the two halves of a surrogate pair.
let private splitsPair (text: string) i =
    if i <= 0 || i >= text.Length then false
    else
        let high = int text.[i - 1]
        let low = int text.[i]
        high >= 0xD800 && high <= 0xDBFF && low >= 0xDC00 && low <= 0xDFFF

/// Shorten text to a pixel width.
let private fitText (fonts: Text.FontData list) (size: float) (maxW: int) (text: string) : string =
    if textWidth fonts size text <= maxW then text
    else
        let mutable n = 0
        let mutable last = min (text.Length - 1) (max 0 maxW)
        while n < last do
            let mid = (n + last + 1) / 2
            if textWidth fonts size (text.Substring(0, mid) + "..") <= maxW then n <- mid else last <- mid - 1
        if splitsPair text n then n <- n - 1
        if n <= 0 then "" else text.Substring(0, n) + ".."

let private ramText (s: State) = string s.FreeMb + " MB"

/// Right edge of the workspace pager, which never moves (98 + 4 * 32).
[<Literal>]
let private prismPagerEnd = 226

[<Literal>]
let private prismLastLevel = 12

/// Label size of a bar with room to spare, and of the popups.
[<Literal>]
let private prismTextSize = 13.0

/// Right-hand controls are placed from the clock leftwards. Levels 1 to 5 give
/// up labels and the memory readout to make room for window tabs. The rest are
/// only for screens where the controls would reach the pager: 6 shortens Rec,
/// then 7 hides the clock, 8 an idle Rec (also in the Apps menu), 9 the network,
/// 10 the input source, 11 the crash notice and 12 the active recording dot.
let private placeControls (s: State) (size: float) (level: int) : PrismBar =
    let panelEnd = s.Width - Composit.Shell.PanelCore.prismInset
    let powerW = if s.PowerEnabled then 30 else 0
    let powerX = if powerW > 0 then panelEnd - 8 - powerW else panelEnd
    let clockRight = if powerW > 0 then powerX - 10 else panelEnd - 14
    let clockX = if level < 7 then clockRight - textWidth s.BoldFonts size "00:00" else -1
    let ramX = if level < 4 then clockX - 20 - textWidth s.Fonts size (ramText s) else -1
    let controlsEnd =
        if level < 4 then ramX - 14
        elif level < 7 then clockX - 14
        else (if powerW > 0 then powerX - 8 else panelEnd - 6)
    // A hidden control takes no gap either.
    let nextEnd x w = if w > 0 then x - 4 else x
    let recLabel = if level < 6 then "Rec" else ""
    let recW =
        if level >= (if s.Recording then prismLastLevel else 8) then 0
        elif recLabel.Length = 0 then 26
        else 30 + textWidth s.BoldFonts size recLabel
    let recX = controlsEnd - recW
    let netLabel = if level < 3 then fitText s.Fonts size (int (size * 10.0)) (WifiMgr.formatTopBarLabel ()) else ""
    let netW =
        if level >= 9 then 0
        elif netLabel.Length = 0 then 26
        else 30 + textWidth s.Fonts size netLabel
    let netX = nextEnd recX recW - netW
    let sourceText = if level < 2 then sourceLabel s.Source else sourceCode s.Source
    let sourceW = if level >= 10 then 0 else 20 + textWidth s.Fonts size sourceText
    let sourceX = nextEnd netX netW - sourceW
    let crashLabel =
        if level = 0 then "Previous crash: View logs"
        elif level < 5 then "Crash logs"
        else ""
    let crashW =
        if not s.CrashNotice || level >= 11 then 0
        elif crashLabel.Length = 0 then 26
        else 30 + textWidth s.BoldFonts size crashLabel
    { TextSize = size
      HasCrash = s.CrashNotice
      PowerX = powerX
      PowerW = powerW
      ClockX = clockX
      RamX = ramX
      RecX = recX
      RecW = recW
      RecLabel = recLabel
      NetX = netX
      NetW = netW
      NetLabel = netLabel
      SourceX = sourceX
      SourceW = sourceW
      SourceText = sourceText
      // Always the left edge of the whole group.
      CrashX = (if crashW > 0 then nextEnd sourceX sourceW - crashW else sourceX)
      CrashW = crashW
      CrashLabel = crashLabel
      TabX = prismPagerEnd + 20
      TabW = 0
      TabFirst = 0
      TabCount = 0 }

let private layoutBar (s: State) : PrismBar =
    let n = s.Windows.Length
    let wanted = if n > 0 then 96 else 0
    let room (bar: PrismBar) = bar.CrashX - 14 - bar.TabX
    // The larger labels are only for a bar which gives nothing up for them:
    // every control in full and every tab on screen.
    let allTabs = n * (72 + prismTabGap) - prismTabGap
    let mutable bar = placeControls s prismTextSize 0
    if room bar < max wanted allTabs || bar.CrashX < prismPagerEnd + 8 then
        let mutable level = 0
        bar <- placeControls s s.FontSize 0
        while level < 5 && room bar < wanted do
            level <- level + 1
            bar <- placeControls s s.FontSize level
        // Still too wide without tabs: keep the controls off the pager.
        while level < prismLastLevel && bar.CrashX < prismPagerEnd + 8 do
            level <- level + 1
            bar <- placeControls s s.FontSize level
    let avail = room bar
    if n = 0 || avail < 56 then bar
    else
        let w = min avail (min 180 (max 72 ((avail - (n - 1) * prismTabGap) / n)))
        let count = min n ((avail + prismTabGap) / (w + prismTabGap))
        // When tabs overflow, the focused one stays visible.
        let mutable focused = 0
        for i = 0 to n - 1 do
            if s.Windows.[i].Focused then focused <- i
        { bar with TabW = w; TabCount = count; TabFirst = max 0 (focused - count + 1) }

/// The geometry on screen, or a fresh one before the first paint.
let private prismBar (s: State) : PrismBar =
    match s.Layout with
    | Some bar -> bar
    | None ->
        let bar = layoutBar s
        s.Layout <- Some bar
        bar

/// Launcher rows per page. This depends on the whole catalog, not the filtered
/// results, so the popup keeps its size while typing.
let private launcherRows (s: State) =
    let total = s.Launcher.Names.Length
    let room = s.Height - Composit.Shell.PanelCore.prismPopupY - Composit.Shell.PanelCore.prismInset - prismRowsTop - prismPad
    if total <= prismMaxRows && total * prismRowH <= room then max 3 total
    else max 1 (min prismMaxRows ((room - prismFooterH) / prismRowH))

/// First result on the page holding the selection.
let private launcherStart (s: State) =
    let rows = launcherRows s
    s.Launcher.Selected / rows * rows

let private prismMenuH (s: State) =
    if s.Menu = InputSources then 5 * prismRowH + 2 * prismPad
    elif s.Menu = Power then 2 * prismRowH + 2 * prismPad
    else
        let rows = launcherRows s
        prismRowsTop + rows * prismRowH + (if s.Launcher.Names.Length > rows then prismFooterH else 0) + prismPad

let private menuX (s: State) =
    if s.Menu = Appearance then
        // Fixed on every theme: stepping presets must not move it from under the pointer.
        max 0 (min Composit.Shell.PanelCore.prismInset (s.Width - Composit.Shell.AppearancePanel.width))
    elif s.Menu = Power then
        let inset = if isFloating () then Composit.Shell.PanelCore.prismInset else 6
        max inset (s.Width - inset - powerMenuW)
    elif isFloating () then
        let inset = Composit.Shell.PanelCore.prismInset
        if s.Menu = InputSources then
            let bar = prismBar s
            max inset (min (s.Width - inset) (bar.SourceX + bar.SourceW) - prismSourceW)
        else inset
    elif s.Menu = InputSources then sourceBtnX s
    else appsMenuX

let private appearanceH (s: State) = Composit.Shell.AppearancePanel.heightFor s.Height

let private menuTop (s: State) =
    if s.Menu = Appearance then
        max 0 (min Composit.Shell.PanelCore.prismPopupY (s.Height - appearanceH s))
    elif isFloating () then Composit.Shell.PanelCore.prismPopupY
    else menuY

let private menuItemCount (s: State) =
    if s.Menu = InputSources then 5
    elif s.Menu = Power then 2
    else appearanceRow s + 1

// Visible rows. An overflowing Apps menu keeps its last row for page navigation.
// The cap of 90 keeps row hit ids (10..99) below the tab ids (100+).
let private menuRows (s: State) =
    let count = menuItemCount s
    if s.Menu = Applications then min count (min 90 (max 2 ((s.Height - menuY - 6) / menuItemH)))
    else count
let private pageSize (s: State) =
    let rows = menuRows s
    if rows < menuItemCount s then rows - 1 else rows
let private lastPage (s: State) = (s.Page + 1) * pageSize s >= menuItemCount s

[<Literal>]
let private navEntry = -1
[<Literal>]
let private noEntry = -2

/// Absolute menu index of a visible row, or navEntry / noEntry.
let private menuEntry (s: State) row =
    let size = pageSize s
    if row < 0 || row >= menuRows s then noEntry
    elif row >= size then navEntry
    else
        let i = s.Page * size + row
        if i < menuItemCount s then i else noEntry

let private menuH (s: State) =
    if s.Menu = Updates then SystemUpdates.Height
    elif s.Menu = Appearance then appearanceH s
    elif isFloating () then prismMenuH s
    else menuRows s * menuItemH + 6
let private popupW (s: State) =
    if s.Menu = Updates then SystemUpdates.Width
    elif s.Menu = Appearance then Composit.Shell.AppearancePanel.width
    elif s.Menu = Power then powerMenuW
    elif isFloating () then (if s.Menu = InputSources then prismSourceW else Composit.Shell.PanelCore.prismMenuWidth)
    else menuW

/// Prism counterpart of menuEntry: the catalog index behind a visible row.
let private prismEntry (s: State) row =
    if s.Menu = InputSources then (if row >= 0 && row < 5 then row else noEntry)
    elif s.Menu = Power then (if row >= 0 && row < 2 then row else noEntry)
    else
        let i = launcherStart s + row
        if row >= 0 && row < launcherRows s && i < s.Launcher.Count then
            Composit.Shell.PanelCore.resultIndex s.Launcher i
        else noEntry

/// Enable the panel's Power menu (Restart / Shut Down). Only enabled when the
/// host supplies an explicit power capability callback.
let enablePower (s: State) =
    if not s.PowerEnabled then
        s.PowerEnabled <- true
        s.Layout <- None
        s.Dirty <- true

/// Add the System Updates entry. `send` queues one request to the provider.
let enableUpdates (s: State) (send: int -> int -> bool) =
#if RBT
    match s.Fonts, s.BoldFonts with
    | regular :: _, bold :: _ -> Wisp.Layout.Font.install regular bold
    | _ -> ()
#endif
    s.UpdatePanel <- Some (SystemUpdates.create send)
    rebuildLauncher s
    s.Page <- 0
    s.Dirty <- true

let popupBounds (s: State) =
    if s.Menu <> Closed then struct (menuX s + popupW s, menuTop s + menuH s)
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
    let shown = fitText fonts size (w - 8) text
    let tx = float x + float (w - textWidth fonts size shown) * 0.5
    cmds
    @ [ FillRect(borderRect, border)
        FillRect(innerRect, bg) ]
    @ emitText fonts size tx (float y + 15.0) fg shown

let private renderBar (s: State) : Framebuffer =
    let w = max 1 s.Width
    let h = height
    let theme = panelTheme ()
    let modern = theme.Name = "Modern"
    let colBarBg = if modern then theme.SurfaceColor else Color.rgb 214uy 214uy 208uy
    let colBorder = if modern then theme.SurfaceLight else Color.rgb 20uy 20uy 20uy
    let colHi = if modern then theme.ControlBg else Color.rgb 248uy 248uy 244uy
    let colBtn = if modern then theme.ControlBg else Color.rgb 228uy 228uy 222uy
    let colBtnHover = if modern then theme.Highlight else Color.rgb 242uy 242uy 236uy
    let colBtnActive = if modern then theme.Highlight else Color.rgb 255uy 255uy 255uy
    let colTabIdle = if modern then theme.SurfaceLight else Color.rgb 198uy 198uy 192uy
    let colText = if modern then theme.TextColor else Color.rgb 16uy 16uy 16uy
    let colRecIdle = Color.rgb 168uy 40uy 40uy
    let colRecActiveBg = Color.rgb 192uy 36uy 36uy
    let colRecActiveFg = Color.rgb 255uy 255uy 255uy
    let colMuted = if modern then theme.TextDimColor else Color.rgb 88uy 88uy 82uy

    let mutable cmds =
        [ Clear colBarBg
          FillRect(rect 0.0 0.0 (float w) 1.0, colHi)
          FillRect(rect 0.0 (float (h - 1)) (float w) 1.0, colBorder) ]

    // 1. Apps launcher button
    let appsBg =
        if s.Menu = Applications then colBtnActive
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
                let f = if tab.Focused then s.BoldFonts else s.Fonts
                let label = fitText f s.FontSize (tw - 16) tab.Title
                cmds <- cmds @ [ FillRect(rect (float tx) 3.0 (float tw) (float (h - 7)), colBorder)
                                 FillRect(rect (float (tx + 1)) 4.0 (float (tw - 2)) (float (h - 9)), bg) ]
                if tab.Focused then
                    cmds <- cmds @ [ FillRect(rect (float (tx + 1)) 4.0 (float (tw - 2)) 2.0, Color.rgb 56uy 88uy 136uy) ]
                cmds <- cmds @ emitText f s.FontSize (float (tx + 8)) 18.0 colText label

    if s.CrashNotice then
        let bg = if s.HoverId = 4 then Color.rgb 255uy 232uy 176uy else Color.rgb 250uy 209uy 132uy
        cmds <- drawButton cmds (crashBtnX s) 3 crashBtnW (h - 7) bg colBorder (Color.rgb 16uy 16uy 16uy) s.BoldFonts s.FontSize "Previous crash: View logs"

    let sourceBg =
        if s.Menu = InputSources || s.HoverId = 5 then Color.rgb 42uy 102uy 185uy
        else Color.rgb 32uy 78uy 147uy
    cmds <- drawButton cmds (sourceBtnX s) 3 sourceBtnW (h - 7) sourceBg colBorder Color.white s.BoldFonts s.FontSize (sourceLabel s.Source)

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
    let netLabel = fitText s.Fonts s.FontSize (netBtnW - 24) (WifiMgr.formatTopBarLabel ())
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

    // 4. Free RAM + UTC clock + optional Power button
    let struct (_, clockStr) = formatClock s.ClockOffsetMs (int64 (nowMs ()))
    let ramStr = string s.FreeMb + " MB"
    let re = rightEdgeX s
    let infoX = float (re - rightInfoW)
    cmds <- cmds @ [ FillRect(rect (infoX - 2.0) 5.0 1.0 (float (h - 11)), Color.rgb 150uy 150uy 144uy) ]
    cmds <- cmds @ emitText s.Fonts s.FontSize (infoX + 8.0) 18.0 colMuted ramStr
    cmds <- cmds @ emitText s.BoldFonts s.FontSize (float (re - 50)) 18.0 colText clockStr
    if s.PowerEnabled then
        let px = powerBtnX s
        let pbg =
            if s.Menu = Power then colBtnActive
            elif s.HoverId = powerHitId then colBtnHover
            else colBtn
        cmds <- drawButton cmds px 3 powerBtnW (h - 7) pbg colBorder colText s.BoldFonts s.FontSize "Power"

    s.Raster.Init w h
    s.Raster.Submit cmds
    s.Raster.Finish ()

let private renderMenu (s: State) : Framebuffer =
    let w = popupW s
    let h = menuH s
    let theme = panelTheme ()
    let modern = theme.Name = "Modern"
    let colBg = if modern then theme.SurfaceColor else Color.rgb 236uy 236uy 230uy
    let colBorder = if modern then theme.ControlBg else Color.rgb 20uy 20uy 20uy
    let colHover = Color.rgb 48uy 82uy 128uy
    let colText = if modern then theme.TextColor else Color.rgb 16uy 16uy 16uy
    let colHoverText = Color.white
    let colSub = if modern then theme.TextDimColor else Color.rgb 96uy 96uy 90uy
    let mutable cmds =
        [ Clear colBorder
          FillRect(rect 1.0 1.0 (float (w - 2)) (float (h - 2)), colBg) ]
    for row = 0 to menuRows s - 1 do
        let i = menuEntry s row
        if i <> noEntry then
            let (label, tag) =
                if i = navEntry then ((if lastPage s then "First page" else "Next page"), "")
                elif s.Menu = InputSources then (sourceName i, (if i = s.Source then "Active" else ""))
                elif s.Menu = Power then (powerLabel i, "")
                else appEntry s i
            let iy = 3 + row * menuItemH
            let hovered = s.HoverId = 10 + row
            if hovered then
                cmds <- cmds @ [ FillRect(rect 3.0 (float iy) (float (w - 6)) (float menuItemH), colHover) ]
            let fg = if hovered then colHoverText else colText
            let tfg = if hovered then Color.rgb 210uy 225uy 245uy else colSub
            // Tags share a column unless one is too wide for it.
            let tagX = if tag.Length = 0 then w - 4 else min (w - 52) (w - 8 - textWidth s.Fonts s.FontSize tag)
            cmds <- cmds @ emitText s.BoldFonts s.FontSize 12.0 (float (iy + 17)) fg (fitText s.BoldFonts s.FontSize (tagX - 20) label)
            cmds <- cmds @ emitText s.Fonts s.FontSize (float tagX) (float (iy + 17)) tfg tag
    s.Raster.Init w h
    s.Raster.Submit cmds
    s.Raster.Finish ()

// ── Floating panel painting ──────────────────────────────

/// Corner radius of controls and rows. Sumi is square throughout.
let private controlRadius (p: Composit.Shell.AppearancePanel.Palette) : float =
    if p.Sumi then 0.0 elif p.Solstice then 12.0 else 8.0

/// Coloured status text. Solstice keeps its labels dark on the light panel;
/// the dot beside them carries the colour.
let private statusText (p: Composit.Shell.AppearancePanel.Palette) (color: Color) : Color =
    if p.Solstice then p.Text else color

let private glassTile (cached: GlassTile option) x y w h radius : GlassTile =
    let version = Composit.Shell.PrismSurface.backdropVersion ()
    match cached with
    | Some t when t.ScreenX = x && t.ScreenY = y && t.Backdrop = version && t.Frost.W = w && t.Frost.H = h -> t
    | _ ->
        { ScreenX = x
          ScreenY = y
          Backdrop = version
          Frost = Composit.Shell.PrismSurface.glass x y w h radius }

let private staleGlass (cached: GlassTile option) =
    match cached with
    | Some t -> t.Backdrop <> Composit.Shell.PrismSurface.backdropVersion ()
    | None -> true

/// Start a frame from its glass, reusing the old pixels when the size matches.
let private glassFrame (old: Framebuffer option) (glass: GlassTile) : Framebuffer =
    let clear = Color.rgba 0uy 0uy 0uy 0uy
    let fb =
        match old with
        | Some f when f.W = glass.Frost.W && f.H = glass.Frost.H -> f
        | _ -> Framebuffer.create glass.Frost.W glass.Frost.H clear
    Raster.dispatch fb (Clear clear)
    Raster.dispatch fb (Blit(glass.Frost, vec2 0.0 0.0, 1.0))
    fb

let private drawText (fb: Framebuffer) fonts size (x: int) (baseline: int) color text =
    for cmd in emitText fonts size (float x) (float baseline) color text do Raster.dispatch fb cmd

let private roundFill (fb: Framebuffer) (x: int) (y: int) (w: int) (h: int) (radius: float) color =
    let area = rect (float x) (float y) (float w) (float h)
    if radius <= 0.0 then Raster.dispatch fb (FillRect(area, color))
    else Raster.dispatch fb (FillRoundedRect(area, radius * 1.0<px>, color))

/// Status dot: round, or square in Sumi.
let private dot (p: Composit.Shell.AppearancePanel.Palette) (fb: Framebuffer) (x: int) (y: int) (radius: float) color =
    if p.Sumi then
        Raster.dispatch fb (
            FillRect(rect (float x - radius + 0.5) (float y - radius + 0.5) (2.0 * radius - 1.0) (2.0 * radius - 1.0), color))
    else Raster.dispatch fb (FillCircle(vec2 (float x) (float y), radius * 1.0<px>, color))

let private drawAll (fb: Framebuffer) (cmds: Cmd list) =
    for cmd in cmds do Raster.dispatch fb cmd

let mutable private barLogged = false

let private renderPrismBar (s: State) : Framebuffer =
    let p = Composit.Shell.AppearancePanel.palette ()
    let radius = controlRadius p
    let inset = Composit.Shell.PanelCore.prismInset
    let bar = layoutBar s
    s.Layout <- Some bar
    if not barLogged then
        barLogged <- true
        putS "[OS-PANEL-BAR] size="; putd (int bar.TextSize)
        putS " clockX="; putd bar.ClockX
        putS " ramX="; putd bar.RamX
        putS " recW="; putd bar.RecW
        putS " tabW="; putd bar.TabW; nl ()
    let glass =
        glassTile s.BarGlass inset inset (max 1 (s.Width - 2 * inset)) Composit.Shell.PanelCore.prismHeight p.Radius
    s.BarGlass <- Some glass
    let fb = glassFrame s.BarFrame glass
    let size = bar.TextSize
    let mid = Composit.Shell.PanelCore.prismHeight / 2
    // Centres the capitals on the mark, dots and pager.
    let baseline = if size > 12.5 then mid + 5 else mid + 4
    // Layout is in screen pixels; the frame starts at the panel inset.
    // Hover is a wash. An open or focused control adds the accent marker.
    let wash x w = roundFill fb (x - inset) prismCtlPad w prismCtlH radius p.Wash
    let marker x w =
        if p.Sumi then roundFill fb (x - inset) (prismCtlPad + prismCtlH - 2) w 2 0.0 p.Accent
        else roundFill fb (x - inset + 10) (prismCtlPad + prismCtlH - 3) (min 16 (w - 20)) 2 1.0 p.Accent
    let separator x =
        if p.Sumi then roundFill fb (x - inset) (mid - 8) 1 16 0.0 p.Line
        else dot p fb (x - inset) mid 1.3 p.Line

    // Apps
    if s.Menu = Applications || s.HoverId = 1 then wash prismAppsX prismAppsW
    if s.Menu = Applications then marker prismAppsX prismAppsW
    let markW = 14
    let labelW = textWidth s.BoldFonts size "Apps"
    let left = prismAppsX - inset + (prismAppsW - markW - 7 - labelW) / 2
    drawAll fb (Composit.Shell.AppearancePanel.mark (float (left + markW / 2)) (float mid))
    drawText fb s.BoldFonts size (left + markW + 7) baseline p.Text "Apps"

    // Workspace pager
    let slotW = Composit.Shell.PanelCore.prismSlotWidth
    let pagerX = Composit.Shell.PanelCore.prismWorkspaceX - inset
    drawAll fb (Composit.Shell.AppearancePanel.pager (float pagerX) 0.0 s.Pager.Value)
    for i = 0 to 3 do
        let number = string (i + 1)
        let covered = abs (s.Pager.Value - float (i * slotW)) < float slotW * 0.5
        let hovered = s.HoverId = 6 + i
        if hovered && not covered then
            roundFill fb (pagerX + i * slotW + 2) (mid - 10) (slotW - 4) 20 (min 10.0 radius) p.Wash
        let x = pagerX + i * slotW + (slotW - textWidth s.BoldFonts size number) / 2
        let color = if covered then p.ActiveText elif hovered then p.Text else p.Dim
        drawText fb s.BoldFonts size x baseline color number

    // Window tabs
    if bar.TabCount > 0 then separator (bar.TabX - 10)
    for i = 0 to bar.TabCount - 1 do
        let tab = s.Windows.[bar.TabFirst + i]
        let x = bar.TabX + i * (bar.TabW + prismTabGap)
        let lit = tab.Focused || s.HoverId = 100 + tab.Sid
        if lit then wash x bar.TabW
        let fonts = if tab.Focused then s.BoldFonts else s.Fonts
        let label = fitText fonts size (bar.TabW - 20) tab.Title
        drawText fb fonts size (x - inset + 10) baseline (if lit then p.Text else p.Dim) label
        if tab.Focused then marker x bar.TabW

    // Status controls: a state dot, then a label where there is room.
    let control hover x w color (label: string) fonts textColor =
        if hover then wash x w
        dot p fb (x - inset + 13) mid 3.5 color
        drawText fb fonts size (x - inset + 22) baseline textColor label
    if bar.CrashW > 0 then
        control (s.HoverId = 4) bar.CrashX bar.CrashW p.Warning bar.CrashLabel s.BoldFonts (statusText p p.Warning)
    if bar.SourceW > 0 then
        if s.Menu = InputSources || s.HoverId = 5 then wash bar.SourceX bar.SourceW
        if s.Menu = InputSources then marker bar.SourceX bar.SourceW
        drawText fb s.Fonts size (bar.SourceX - inset + 10) baseline p.Text bar.SourceText
    let wifi = WifiMgr.getState ()
    let netColor =
        if wifi = WifiMgr.StateOnline || wifi = WifiMgr.StateConnected || WifiMgr.getIp () <> 0 then
            // Sumi's vermilion accent would read as a fault here.
            (if p.Sumi then p.Text else p.Accent)
        elif wifi = WifiMgr.StateScanning || wifi = WifiMgr.StateConnecting then p.Warning
        // On a narrow screen the dot is the whole control, so it stays visible.
        else p.Dim
    if bar.NetW > 0 then
        control (s.HoverId = 3) bar.NetX bar.NetW netColor bar.NetLabel s.Fonts p.Text
    let recColor, recText =
        if s.Recording then p.Error, statusText p p.Error
        elif s.RecTrigger <> 0 then p.Error, p.Text
        else p.Dim, p.Dim
    if bar.RecW > 0 then
        if s.Recording then
            roundFill fb (bar.RecX - inset) prismCtlPad bar.RecW prismCtlH radius (Color.rgba p.Error.R p.Error.G p.Error.B 46uy)
        control (s.HoverId = 2) bar.RecX bar.RecW recColor bar.RecLabel s.BoldFonts recText
    if bar.ClockX >= 0 then separator (bar.RecX + bar.RecW + 7)

    // Readouts + Power button
    if bar.RamX >= 0 then
        drawText fb s.Fonts size (bar.RamX - inset) baseline p.Dim (ramText s)
        separator (bar.ClockX - 10)
    if bar.ClockX >= 0 then
        let struct (_, clock) = formatClock s.ClockOffsetMs (int64 (nowMs ()))
        drawText fb s.BoldFonts size (bar.ClockX - inset) baseline p.Text clock
    if bar.PowerW > 0 then
        if s.Menu = Power || s.HoverId = powerHitId then wash bar.PowerX bar.PowerW
        if s.Menu = Power then marker bar.PowerX bar.PowerW
        // Clean IEC power glyph (ring + top stem)
        let cx = float (bar.PowerX - inset + bar.PowerW / 2)
        let cy = float mid + 1.0
        let fg = if s.Menu = Power then p.Accent else p.Text
        let ring =
            Raster.roundedRectPath (rect (cx - 5.5) (cy - 5.5) 11.0 11.0) 5.5<px>
            @ Raster.roundedRectPath (rect (cx - 3.8) (cy - 3.8) 7.6 7.6) 3.8<px>
        Raster.dispatch fb (AntiAlias(4, [ FillPath(ring, Solid fg, EvenOdd) ]))
        Raster.dispatch fb (Line(vec2 cx (cy - 7.0), vec2 cx (cy - 1.0), fg, 1.8<px>))
    fb

let private drawPrismRow (s: State) (p: Composit.Shell.AppearancePanel.Palette) fb w y selected (label: string) (tag: string) =
    if selected then
        roundFill fb 8 y (w - 16) (prismRowH - 2) (controlRadius p) p.Wash
        if p.Sumi then roundFill fb 8 y 3 (prismRowH - 2) 0.0 p.Accent
        else roundFill fb 12 (y + 9) 3 (prismRowH - 20) 1.5 p.Accent
    let tagW = textWidth s.Fonts s.FontSize tag
    let baseline = y + prismRowH / 2 + 4
    let fonts = if selected then s.BoldFonts else s.Fonts
    drawText fb fonts prismTextSize 24 baseline p.Text (fitText fonts prismTextSize (w - 56 - tagW) label)
    drawText fb s.Fonts s.FontSize (w - 20 - tagW) baseline (if selected then p.Text else p.Dim) tag

let private drawLauncher (s: State) (p: Composit.Shell.AppearancePanel.Palette) fb w =
    let core = s.Launcher
    let radius = controlRadius p
    // Search field, with the accent under it because it always has the keyboard.
    let fieldW = w - 2 * prismPad
    roundFill fb prismPad prismPad fieldW 36 radius p.Field
    let edge = int radius
    roundFill fb (prismPad + edge) (prismPad + 34) (fieldW - 2 * edge) 2 0.0 p.Accent
    // The lens is a ring, so it works over a translucent field.
    let ring = Raster.roundedRectPath (rect 21.5 21.5 11.0 11.0) 5.5<px> @ Raster.roundedRectPath (rect 23.0 23.0 8.0 8.0) 4.0<px>
    Raster.dispatch fb (AntiAlias(4, [ FillPath(ring, Solid p.Dim, EvenOdd) ]))
    Raster.dispatch fb (Line(vec2 31.0 31.0, vec2 35.0 35.0, p.Dim, 1.6<px>))
    // A long query shows its end, where typing happens.
    let mutable query = core.Query
    while query.Length > 1 && textWidth s.Fonts prismTextSize query > w - 72 do
        query <- query.Substring (if splitsPair query 1 then 2 else 1)
    let caret = 44 + (if query.Length = 0 then 0 else textWidth s.Fonts prismTextSize query + 1)
    if query.Length = 0 then drawText fb s.Fonts prismTextSize 49 33 p.Dim "Search apps"
    else drawText fb s.Fonts prismTextSize 44 33 p.Text query
    roundFill fb caret 20 2 16 (min 1.0 radius) p.Accent

    let rows = launcherRows s
    let start = launcherStart s
    if core.Count = 0 then
        let text = if core.Names.Length = 0 then "No apps available" else "No matching apps"
        let x = (w - textWidth s.Fonts prismTextSize text) / 2
        drawText fb s.Fonts prismTextSize x (prismRowsTop + rows * prismRowH / 2 + 4) p.Dim text
    for row = 0 to min rows (core.Count - start) - 1 do
        let result = start + row
        let label, tag = appEntry s (Composit.Shell.PanelCore.resultIndex core result)
        drawPrismRow s p fb w (prismRowsTop + row * prismRowH) (result = core.Selected) label tag
    if core.Count > rows then
        let y = prismRowsTop + rows * prismRowH
        let pages = (core.Count + rows - 1) / rows
        let page = start / rows + 1
        if s.HoverId = prismNavHit then roundFill fb 8 (y + 2) (w - 16) (prismFooterH - 4) radius p.Wash
        drawText fb s.Fonts prismTextSize 24 (y + 20) p.Dim (string page + " of " + string pages)
        let next = if page = pages then "First page" else "Next page"
        drawText fb s.BoldFonts prismTextSize (w - 20 - textWidth s.BoldFonts prismTextSize next) (y + 20) p.Text next

let private renderPrismMenu (s: State) : Framebuffer =
    let p = Composit.Shell.AppearancePanel.palette ()
    let w = popupW s
    let glass = glassTile s.MenuGlass (menuX s) (menuTop s) w (menuH s) p.Radius
    s.MenuGlass <- Some glass
    let fb = glassFrame s.MenuFrame glass
    if s.Menu = InputSources then
        for row = 0 to 4 do
            let tag = if row = s.Source then "Active" else ""
            drawPrismRow s p fb w (prismPad + row * prismRowH) (row = s.SourceRow) (sourceName row) tag
    elif s.Menu = Power then
        for row = 0 to 1 do
            drawPrismRow s p fb w (prismPad + row * prismRowH) (row = s.PowerRow) (powerLabel row) ""
    else drawLauncher s p fb w
    fb

/// The shared appearance popup, opaque and identical over every panel style.
let private renderAppearance (s: State) : Framebuffer option =
    match s.Fonts, s.BoldFonts with
    | regular :: _, bold :: _ ->
        let h = appearanceH s
        s.Raster.Init Composit.Shell.AppearancePanel.width h
        s.Raster.Submit (Composit.Shell.AppearancePanel.paint regular bold h s.AppearanceRow)
        Some (s.Raster.Finish ())
    | _ -> None

let private renderPopup (s: State) : Framebuffer option =
    match s.Menu, s.UpdatePanel with
    | Closed, _ -> None
    | Updates, Some updates -> Some (SystemUpdates.paint updates)
    | Updates, None -> None
    | Appearance, _ -> renderAppearance s
    | _ -> Some (if isFloating () then renderPrismMenu s else renderMenu s)

let ensureFrames (s: State) =
    syncAppearance s |> ignore
    let prism = isFloating ()
    // A bar painted for the other style is the wrong height.
    match s.BarFrame with
    | Some fb when fb.H <> (if prism then Composit.Shell.PanelCore.prismHeight else height) -> s.Dirty <- true
    | _ -> ()
    if prism then
        // The wallpaper and the crash notice can change without marking us dirty.
        let noticeChanged = match s.Layout with Some bar -> bar.HasCrash <> s.CrashNotice | None -> true
        if s.Dirty || s.BarDirty || s.BarFrame.IsNone || noticeChanged || staleGlass s.BarGlass then
            s.BarFrame <- Some (renderPrismBar s)
        let menuGlassStale = (s.Menu = Applications || s.Menu = InputSources || s.Menu = Power) && staleGlass s.MenuGlass
        if s.Dirty || menuGlassStale then s.MenuFrame <- renderPopup s
        s.BarDirty <- false
        s.Dirty <- false
    elif s.Dirty || s.BarFrame.IsNone then
        s.BarFrame <- Some (renderBar s)
        s.MenuFrame <- renderPopup s
        s.Dirty <- false

let setItems (s: State) (items: (string * string)[]) =
    s.Items <- items
    rebuildLauncher s
    s.Page <- 0
    s.Dirty <- true

/// Show a workspace as current. The host calls this once it has switched.
let setWorkspace (s: State) (id: int) : unit =
    if id >= 0 && id <= 3 && id <> s.Workspace then
        s.Workspace <- id
        if isFloating () && not (pagerStill s) then
            // Retargeting mid-flight keeps the clock, and so the velocity.
            if not s.PagerActive then s.PagerMs <- int64 (nowMs ())
            s.PagerActive <- true
        else
            Composit.Motion.step s.Pager 0 (float (id * Composit.Shell.PanelCore.prismSlotWidth)) true |> ignore
            s.PagerActive <- false
        s.BarDirty <- true

let setReducedMotion (s: State) (reduced: bool) : unit =
    if s.ReducedMotion <> reduced then
        s.ReducedMotion <- reduced
        if reduced && s.PagerActive then
            Composit.Motion.step s.Pager 0 (float (s.Workspace * Composit.Shell.PanelCore.prismSlotWidth)) true |> ignore
            s.PagerActive <- false
            s.BarDirty <- true

let isAnimating (s: State) : bool = s.PagerActive

let setSize (s: State) width height =
    if s.Width <> width || s.Height <> height then
        s.Width <- width
        s.Height <- height
        s.Layout <- None
        s.Page <- 0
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
    let mutable changed = syncAppearance s
    match s.UpdatePanel with
    | Some updates when s.Menu = Updates && SystemUpdates.dirty updates ->
        s.Dirty <- true
        changed <- true
    | _ -> ()
    let wg = WifiMgr.getGen ()
    if wg <> s.LastWifiGen then
        s.LastWifiGen <- wg
        s.Dirty <- true
        changed <- true
    let now = int64 (nowMs ())
    if s.PagerActive && now > s.PagerMs then
        let elapsed = int (min 100L (now - s.PagerMs))
        s.PagerMs <- now
        // The step that settles still repaints, so the last frame is exact.
        s.PagerActive <-
            Composit.Motion.step s.Pager elapsed (float (s.Workspace * Composit.Shell.PanelCore.prismSlotWidth)) (pagerStill s)
        s.BarDirty <- true
    if s.BarDirty && isFloating () then changed <- true
    if now - s.LastSampleMs >= 1000L then
        s.LastSampleMs <- now
        let struct (minute, _) = formatClock s.ClockOffsetMs now
        let freeMb = (pageFreeCount () * 4) / 1024
        if minute <> s.ClockMinute || freeMb <> s.FreeMb then
            s.ClockMinute <- minute
            s.FreeMb <- freeMb
            if isFloating () then s.BarDirty <- true else s.Dirty <- true
            changed <- true
    changed

let setSource (s: State) source =
    if s.Source <> source then
        s.Source <- source
        s.Dirty <- true

let setRecording (s: State) recording =
    if s.Recording <> recording then
        s.Recording <- recording
        rebuildLauncher s
        s.Dirty <- true

let inBar (_s: State) y =
    if isFloating () then y >= Composit.Shell.PanelCore.prismInset && y < Composit.Shell.PanelCore.prismTop
    else y >= 0 && y < height

let inMenu (s: State) x y =
    s.Menu <> Closed && x >= menuX s && x < menuX s + popupW s && y >= menuTop s && y < menuTop s + menuH s

let captures (s: State) x y =
    let inset = Composit.Shell.PanelCore.prismInset
    s.PressHeld || inBar s y && (not (isFloating ()) || (x >= inset && x < s.Width - inset)) || inMenu s x y

let private prismHit (s: State) x y =
    if inMenu s x y then
        let px = x - menuX s
        let py = y - menuTop s
        // The updates and appearance popups do their own hit testing.
        if s.Menu = Updates || s.Menu = Appearance || px < 8 || px >= popupW s - 8 then 0
        else
            let top = if s.Menu = InputSources || s.Menu = Power then prismPad else prismRowsTop
            let rows =
                if s.Menu = InputSources then 5
                elif s.Menu = Power then 2
                else launcherRows s
            if py < top then 0
            else
                let row = (py - top) / prismRowH
                if row < rows then (if prismEntry s row <> noEntry then 10 + row else 0)
                elif s.Menu = Applications && s.Launcher.Count > rows && py < top + rows * prismRowH + prismFooterH then prismNavHit
                else 0
    else
        let top = Composit.Shell.PanelCore.prismInset + prismCtlPad
        if y < top || y >= top + prismCtlH then 0
        else
            let bar = prismBar s
            let within left w = x >= left && x < left + w
            let pagerX = Composit.Shell.PanelCore.prismWorkspaceX
            let slotW = Composit.Shell.PanelCore.prismSlotWidth
            if within prismAppsX prismAppsW then 1
            elif within pagerX (4 * slotW) then 6 + (x - pagerX) / slotW
            elif within bar.RecX bar.RecW then 2
            elif within bar.NetX bar.NetW then 3
            elif bar.HasCrash && within bar.CrashX bar.CrashW then 4
            elif within bar.SourceX bar.SourceW then 5
            elif bar.PowerW > 0 && within bar.PowerX bar.PowerW then powerHitId
            else
                let mutable found = 0
                for i = 0 to bar.TabCount - 1 do
                    // The window list can shrink before the next paint.
                    let index = bar.TabFirst + i
                    if index < s.Windows.Length && within (bar.TabX + i * (bar.TabW + prismTabGap)) bar.TabW then
                        found <- 100 + s.Windows.[index].Sid
                found

let private hitTest (s: State) x y =
    if isFloating () then prismHit s x y
    elif inMenu s x y then
        // The updates and appearance popups do their own hit testing.
        if s.Menu = Updates || s.Menu = Appearance then 0
        else
            let row = (y - menuY - 3) / menuItemH
            if menuEntry s row <> noEntry then 10 + row else 0
    elif inBar s y then
        if x >= appsBtnX && x < appsBtnX + appsBtnW && y >= 3 && y < height - 4 then 1
        else
            let rx = recBtnX s
            let nx = netBtnX s
            if x >= rx && x < rx + recBtnW && y >= 3 && y < height - 4 then 2
            elif x >= nx && x < nx + netBtnW && y >= 3 && y < height - 4 then 3
            elif s.CrashNotice && x >= crashBtnX s && x < crashBtnX s + crashBtnW && y >= 3 && y < height - 4 then 4
            elif x >= sourceBtnX s && x < sourceBtnX s + sourceBtnW && y >= 3 && y < height - 4 then 5
            elif s.PowerEnabled && x >= powerBtnX s && x < powerBtnX s + powerBtnW && y >= 3 && y < height - 4 then powerHitId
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
    // A release outside the popup never reaches the panel, so leaving it
    // cancels a held button.
    match s.UpdatePanel with
    | Some updates when s.Menu = Updates && not (inMenu s x y) -> SystemUpdates.cancelPointer updates
    | _ -> ()
    let hid = hitTest s x y
    // In floating menus the pointer and the arrow keys move the same highlight.
    let mutable moved = false
    if s.Menu = Appearance && inMenu s x y then
        let row = Composit.Shell.AppearancePanel.hover (appearanceH s) s.AppearanceRow (x - menuX s) (y - menuTop s)
        moved <- row <> s.AppearanceRow
        s.AppearanceRow <- row
    elif hid >= 10 && hid < prismNavHit && isFloating () then
        if s.Menu = InputSources then
            moved <- s.SourceRow <> hid - 10
            s.SourceRow <- hid - 10
        elif s.Menu = Power then
            moved <- s.PowerRow <> hid - 10
            s.PowerRow <- hid - 10
        elif s.Menu = Applications then
            let selected = launcherStart s + hid - 10
            moved <- s.Launcher.Selected <> selected
            s.Launcher.Selected <- selected
    if hid <> s.HoverId || moved then
        s.HoverId <- hid
        s.Dirty <- true
        true
    else false

let dismiss (s: State) : bool =
    s.PressHeld <- false
    if s.Menu <> Closed then
        match s.UpdatePanel with
        | Some updates when s.Menu = Updates -> SystemUpdates.closed updates
        | _ -> ()
        Composit.Shell.PanelCore.dismiss s.Launcher
        s.Menu <- Closed
        s.HoverId <- 0
        s.Dirty <- true
        true
    else false

let private openMenu (s: State) menu =
    s.Menu <- menu
    s.Page <- 0
    if menu = Applications then Composit.Shell.PanelCore.show s.Launcher
    s.SourceRow <- s.Source
    s.PowerRow <- 0
    s.AppearanceRow <- 0
    s.Dirty <- true

/// Act on an absolute Apps index. Clicks and Enter both end here, with the
/// menu already dismissed.
let private openEntry (s: State) entry : Action =
    if entry < 0 then NoAction
    elif entry < s.Items.Length then LaunchApp entry
    elif s.RecTrigger <> 0 && entry = s.Items.Length then ToggleRecord
    elif s.UpdatePanel.IsSome && entry = updatesRow s then
        s.Menu <- Updates
        s.Dirty <- true
        SystemUpdates.opened s.UpdatePanel.Value
        putS "[UPDATES] panel open\n"
        NoAction
    elif entry = appearanceRow s then
        openMenu s Appearance
        NoAction
    else NoAction

/// Open or close the appearance popup, on every theme.
let toggleAppearance (s: State) : unit =
    let wasOpen = s.Menu = Appearance
    dismiss s |> ignore
    if not wasOpen then openMenu s Appearance

/// Take the row returned by the shared popup after it handled input; negative
/// closes it. The popup may have changed the theme, and with it this panel.
let private appearanceResult (s: State) row =
    if row < 0 then dismiss s |> ignore
    else s.AppearanceRow <- row
    syncAppearance s |> ignore
    s.Dirty <- true

/// Open or close the floating launcher. Classic themes have no keyboard launcher.
let toggleLauncher (s: State) : unit =
    if isFloating () then
        let wasOpen = s.Menu = Applications
        dismiss s |> ignore
        if not wasOpen then openMenu s Applications

let private sourceKey (s: State) evdev : Action =
    if evdev = 28 || evdev = 96 then
        let row = s.SourceRow
        dismiss s |> ignore
        SelectSource row
    elif evdev = 1 then
        dismiss s |> ignore
        NoAction
    else
        let row =
            if evdev = 102 then 0
            elif evdev = 107 then 4
            elif evdev = 103 then (s.SourceRow + 4) % 5
            elif evdev = 108 then (s.SourceRow + 1) % 5
            else s.SourceRow
        if row <> s.SourceRow then
            s.SourceRow <- row
            s.Dirty <- true
        NoAction

let private powerKey (s: State) evdev : Action =
    if evdev = 28 || evdev = 96 then
        let row = s.PowerRow
        dismiss s |> ignore
        PowerCommand (if row = 0 then PowerRestart else PowerShutdown)
    elif evdev = 1 then
        dismiss s |> ignore
        NoAction
    else
        let row =
            if evdev = 102 then 0
            elif evdev = 107 then 1
            elif evdev = 103 || evdev = 108 then 1 - s.PowerRow
            else s.PowerRow
        if row <> s.PowerRow then
            s.PowerRow <- row
            s.Dirty <- true
        NoAction

let private launcherKey (s: State) evdev : Action =
    let entry = Composit.Shell.PanelCore.prismKey s.Launcher evdev
    s.Dirty <- true
    // Enter on a result and Escape both close the core first.
    if not s.Launcher.Open then dismiss s |> ignore
    openEntry s entry

/// Keyboard input for the appearance popup on every theme, and for the floating
/// launcher, input-source and power menus. None passes the key on; Some NoAction consumes it.
let key (s: State) (evdev: int) (pressed: bool) : Action option =
    // Held keys are checked first: the press may have changed the theme.
    let held = List.exists (fun k -> k = evdev) s.HeldKeys
    if not pressed then
        // A window that saw the press must also see the release.
        if held then
            s.HeldKeys <- List.filter (fun k -> k <> evdev) s.HeldKeys
            Some NoAction
        else None
    elif s.Menu = Appearance then
        if not held then s.HeldKeys <- evdev :: s.HeldKeys
        // Only Up and Down repeat. A repeated step would rebuild the desktop each
        // time, and the Enter which opened the popup may still be down.
        if not held || evdev = 103 || evdev = 108 then
            appearanceResult s (Composit.Shell.AppearancePanel.key s.AppearanceRow evdev)
        Some NoAction
    elif s.Menu = Power then
        if not held then s.HeldKeys <- evdev :: s.HeldKeys
        Some (powerKey s evdev)
    elif isFloating () && (s.Menu = Applications || s.Menu = InputSources) then
        if not held then s.HeldKeys <- evdev :: s.HeldKeys
        Some (if s.Menu = Applications then launcherKey s evdev else sourceKey s evdev)
    // Enter still repeating after it closed the menu.
    elif held then Some NoAction
    else None

let private updatesButton (s: State) updates x y down =
    let px = x - menuX s
    let py = y - menuTop s
    if down then SystemUpdates.pointerDown updates px py
    else SystemUpdates.pointerUp updates px py
    if SystemUpdates.takeClose updates then dismiss s |> ignore
    s.Dirty <- true

let private panelButton (s: State) x y down : Action =
    let inUpdates = s.Menu = Updates && s.UpdatePanel.IsSome && inMenu s x y
    if inUpdates then
        updatesButton s s.UpdatePanel.Value x y down
        NoAction
    elif not down then NoAction
    elif s.Menu = Appearance && inMenu s x y then
        let row = Composit.Shell.AppearancePanel.click (appearanceH s) s.AppearanceRow (x - menuX s) (y - menuTop s)
        appearanceResult s row
        NoAction
    elif isFloating () && inMenu s x y && hitTest s x y = prismNavHit then
        // Turning the page keeps the query and moves the selection with it.
        let next = launcherStart s + launcherRows s
        s.Launcher.Selected <- (if next < s.Launcher.Count then next else 0)
        s.Dirty <- true
        NoAction
    // The search field and the popup's margins do not close it.
    elif isFloating () && inMenu s x y && hitTest s x y = 0 then NoAction
    else
        let hid = hitTest s x y
        let menu = s.Menu
        // Resolve the row before dismiss closes the menu. Only hits inside the
        // popup name an entry; bar hits never do.
        let entry =
            if hid >= 10 && inMenu s x y then
                (if isFloating () then prismEntry s (hid - 10) else menuEntry s (hid - 10))
            else noEntry
        let nextPage = if lastPage s then 0 else s.Page + 1
        dismiss s |> ignore
        match hid with
        | 1 | 5 ->
            let requested = if hid = 1 then Applications else InputSources
            if menu <> requested then openMenu s requested
            s.Page <- 0
            s.Dirty <- true
            NoAction
        | h when h = powerHitId ->
            if menu <> Power && s.PowerEnabled then openMenu s Power
            s.Dirty <- true
            NoAction
        | 6 | 7 | 8 | 9 -> SwitchWorkspace (hid - 6)
        | 2 -> ToggleRecord
        | 3 -> OpenNetwork
        | 4 -> ViewCrash
        | _ when menu = InputSources && entry >= 0 -> SelectSource entry
        | _ when menu = Power && entry >= 0 ->
            PowerCommand (if entry = 0 then PowerRestart else PowerShutdown)
        | _ when menu = Applications && entry = navEntry ->
            s.Menu <- Applications
            s.Page <- nextPage
            s.HoverId <- hid
            NoAction
        | _ when menu = Applications && entry >= 0 -> openEntry s entry
        | h when h >= 100 -> FocusWindow (h - 100)
        | _ -> NoAction

let button (s: State) x y down : Action =
    s.PressHeld <- false
    let before = s.Menu
    let action = panelButton s x y down
    // Opening, restyling or closing the popup can leave the pointer over a window
    // which never saw this press, so keep the release too.
    if down && (before = Appearance || s.Menu = Appearance) then s.PressHeld <- true
    action

let blit (s: State) (target: int64) stride bx0 by0 bx1 by1 =
    ensureFrames s
    let inset = if isFloating () then Composit.Shell.PanelCore.prismInset else 0
    match s.BarFrame with
    | Some fb -> Overlay.blit target stride bx0 by0 bx1 by1 inset inset fb
    | None -> ()
    if s.Menu <> Closed then
        match s.MenuFrame with
        | Some fb -> Overlay.blit target stride bx0 by0 bx1 by1 (menuX s) (menuTop s) fb
        | None -> ()
