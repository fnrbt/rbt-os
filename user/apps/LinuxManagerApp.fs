module LinuxManagerApp

// Capability-isolated Dinah/Wisp classic Tk 8.6-style Linux Manager GUI.
//
// Design:
// - Visual chrome mirrors os/dinah_wisp_app.fs (#D9D9D9 gray chrome, 3D raised
//   bevel buttons, sunken white panes, sunken status cells, etched dividers).
// - Pure Model / UiEvent / UiAction / Layout / RenderCmd / HitTest core with
//   zero BCL calls and zero module-level mutables, so it compiles cleanly under
//   both `dotnet fsi --define:HOST_TEST` and `rbtc --kernel --define HOST_TEST`.
// - Strictly capability-scoped: emits UiAction values for the host/Dinah
//   LinuxRun/1 orchestrator; zero ambient sockets, files, or globals.

// ============================================================================
// Constants & Classic Tk 8.6 / wm2 Palette (0xRRGGBB)
// ============================================================================

[<Literal>]
let TabCompartments = 0
[<Literal>]
let TabFlatpaks = 1
[<Literal>]
let TabPodman = 2

// Linux evdev key codes (matches Input / RawSurface key events: 0x01010000 | code)
[<Literal>]
let KeyEsc = 1
[<Literal>]
let Key1 = 2
[<Literal>]
let Key2 = 3
[<Literal>]
let Key3 = 4
[<Literal>]
let KeyTab = 15
[<Literal>]
let KeyEnter = 28
[<Literal>]
let KeySpace = 57
[<Literal>]
let KeyUp = 103
[<Literal>]
let KeyDown = 108

// Classic Tk 8.6 chrome colors (aligned with os/dinah_wisp_app.fs)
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
let ColSelectBg = 0xDCE8F5
[<Literal>]
let ColSelectBorder = 0x2B6CB0
[<Literal>]
let ColInk = 0x111111
[<Literal>]
let ColText = 0x333333
[<Literal>]
let ColMuted = 0x555555
[<Literal>]
let ColDisabled = 0x808080
[<Literal>]
let ColWhite = 0xFFFFFF
[<Literal>]
let ColShadow = 0x707070
[<Literal>]
let ColPaneShadow = 0x6A6A6A
[<Literal>]
let ColCellShadow = 0x808080
[<Literal>]
let ColInnerBorder = 0x333333
[<Literal>]
let ColBtnFace = 0xE4E4E4
[<Literal>]
let ColBtnHover = 0xEFEFEF
[<Literal>]
let ColBtnPressed = 0xCCCCCC
[<Literal>]
let ColBtnOuter = 0x505050
[<Literal>]
let ColBtnOuterDefault = 0x1F1F1F
[<Literal>]
let ColRunBg = 0xE2F2E6
[<Literal>]
let ColRunBorder = 0x1D6F42
[<Literal>]
let ColRunFg = 0x14532D
[<Literal>]
let ColStopBg = 0xFDE8E8
[<Literal>]
let ColStopFg = 0x991B1B
[<Literal>]
let ColDangerFg = 0x7F1D1D
[<Literal>]
let ColWarnBg = 0xFEF3C7
[<Literal>]
let ColWarnFg = 0x92400E
[<Literal>]
let ColLogBg = 0xF7F7F5
[<Literal>]
let ColLogFg = 0x1E2430
[<Literal>]
let ColTabInactive = 0xCECECE

// 7 enforced accent marking colors
[<Literal>]
let HexRed = 0xC93B3B
[<Literal>]
let HexOrange = 0xD97724
[<Literal>]
let HexAmber = 0xC89D1A
[<Literal>]
let HexGreen = 0x2E8B57
[<Literal>]
let HexBlue = 0x2B6CB0
[<Literal>]
let HexPurple = 0x7B4EA3
[<Literal>]
let HexGray = 0x5A626A

// ============================================================================
// Pure Domain Types
// ============================================================================

type CompartmentMode =
    | CoKernel
    | Persistent
    | Ephemeral

type MarkingColor =
    | Red
    | Orange
    | Amber
    | Green
    | Blue
    | Purple
    | Gray

type NetPolicy =
    | NetOff
    | NetAllowlist
    | NetFull

type ToolchainCache =
    | Cached
    | FetchViaPodman

type Toolchain =
    { Id: string
      Label: string
      Enabled: bool
      Cache: ToolchainCache }

type VfsGrant =
    { Id: int
      Path: string
      ReadWrite: bool }

type Compartment =
    { Id: int
      Label: string
      Mode: CompartmentMode
      Running: bool
      Color: MarkingColor
      ForceSsd: bool
      ShareNix: bool
      Toolchains: Toolchain[]
      Net: NetPolicy
      Audio: bool
      Clipboard: bool
      VfsGrants: VfsGrant[] }

type FlatpakApp =
    { AppId: string
      Name: string
      ProfileId: string
      PortalGrants: int
      ProfileSeq: int }

type PodmanSummary =
    { ServiceLabel: string
      ServiceOnline: bool
      RunningContainers: int
      StoppedContainers: int
      CachedImages: int
      NixStoreMb: int }

type Rect =
    { X: int
      Y: int
      W: int
      H: int }

type HitTarget =
    | HitTab of int
    | HitCompartmentRow of int
    | HitCreatePersistent
    | HitCreateEphemeral
    | HitStartStop
    | HitRollback
    | HitDelete
    | HitColorSwatch of MarkingColor
    | HitShareNix
    | HitToolchain of string
    | HitSyncNix
    | HitNetPolicy of NetPolicy
    | HitAudio
    | HitClipboard
    | HitVfsGrantRow of int
    | HitGrantVfs
    | HitRevokeVfs
    | HitFlatpakRow of int
    | HitFlatpakLaunch
    | HitFlatpakNewProfile
    | HitFlatpakResetProfile
    | HitFlatpakPortalGrants
    | HitOpenContainers

type HitBox =
    { Target: HitTarget
      Rect: Rect
      Label: string
      Enabled: bool }

type RenderCmd =
    | Clear of color: int
    | FillRect of rect: Rect * color: int
    | BevelFrame of rect: Rect * fill: int * tl: int * br: int * outer: int
    | SunkenPane of rect: Rect * fill: int
    | SunkenCell of rect: Rect * fill: int
    | EtchedHLine of x: int * y: int * w: int
    | Swatch of rect: Rect * color: int * selected: bool
    | Dot of cx: int * cy: int * r: int * color: int
    | Text of x: int * y: int * size: int * bold: bool * color: int * text: string

type UiEvent =
    | Click of x: int * y: int
    | PointerMove of x: int * y: int
    | PointerUp
    | Key of code: int * shift: bool
    | SetTab of tab: int
    | SelectCompartment of id: int
    | SelectFlatpak of index: int
    | SelectVfsGrant of index: int
    | ScrollCompartments of delta: int
    | Resize of width: int * height: int

type UiAction =
    | CreatePersistent
    | CreateEphemeral
    | StartCompartment of id: int
    | StopCompartment of id: int
    | RollbackCompartment of id: int
    | DeleteCompartment of id: int
    | SetMarkingColor of id: int * color: MarkingColor
    | ToggleShareNix of id: int * enabled: bool
    | ToggleToolchain of id: int * toolchainId: string * enabled: bool
    | SyncNixClosures of id: int
    | SetNetPolicy of id: int * policy: NetPolicy
    | ToggleAudio of id: int * enabled: bool
    | ToggleClipboard of id: int * enabled: bool
    | GrantVfs of id: int * path: string * readWrite: bool
    | RevokeVfs of id: int * grantId: int
    | LaunchFlatpak of appId: string * profileId: string
    | NewFlatpakProfile of appId: string
    | ResetFlatpakProfile of appId: string * profileId: string
    | OpenContainersApp

type Model =
    { WinW: int
      WinH: int
      ActiveTab: int
      Compartments: Compartment[]
      SelectedCompId: int
      CompScroll: int
      SelectedGrantIdx: int
      NextCompId: int
      NextGrantId: int
      Flatpaks: FlatpakApp[]
      SelectedFlatpakIdx: int
      PortalGrantsOpen: bool
      Podman: PodmanSummary
      FocusIndex: int
      HoverTarget: HitTarget option
      PressedTarget: HitTarget option
      StatusText: string
      StatusOk: bool }

// ============================================================================
// Pure Helpers (no BCL dependencies — safe for both fsi and rbtc)
// ============================================================================

let allColors : MarkingColor[] =
    [| Red; Orange; Amber; Green; Blue; Purple; Gray |]

let colorHex (c: MarkingColor) : int =
    match c with
    | Red -> HexRed
    | Orange -> HexOrange
    | Amber -> HexAmber
    | Green -> HexGreen
    | Blue -> HexBlue
    | Purple -> HexPurple
    | Gray -> HexGray

let colorName (c: MarkingColor) : string =
    match c with
    | Red -> "red"
    | Orange -> "orange"
    | Amber -> "amber"
    | Green -> "green"
    | Blue -> "blue"
    | Purple -> "purple"
    | Gray -> "gray"

let modeBadge (m: CompartmentMode) : string =
    match m with
    | CoKernel -> "SYSTEM"
    | Persistent -> "PERSIST"
    | Ephemeral -> "EPHEM"

let netPolicyName (p: NetPolicy) : string =
    match p with
    | NetOff -> "Off"
    | NetAllowlist -> "Allowlist"
    | NetFull -> "Full"

let private clampInt (lo: int) (hi: int) (v: int) : int =
    if hi < lo then lo
    elif v < lo then lo
    elif v > hi then hi
    else v

let private truncate (s: string) (maxChars: int) : string =
    if maxChars <= 0 then ""
    elif s.Length <= maxChars then s
    elif maxChars <= 3 then s.Substring(0, maxChars)
    else s.Substring(0, maxChars - 2) + ".."

let mkRect (x: int) (y: int) (w: int) (h: int) : Rect =
    { X = x
      Y = y
      W = if w < 0 then 0 else w
      H = if h < 0 then 0 else h }

let pointInRect (r: Rect) (x: int) (y: int) : bool =
    r.W > 0 && r.H > 0 && x >= r.X && x < r.X + r.W && y >= r.Y && y < r.Y + r.H

let rectsOverlap (a: Rect) (b: Rect) : bool =
    if a.W <= 0 || a.H <= 0 || b.W <= 0 || b.H <= 0 then false
    else
        let ax2 = a.X + a.W
        let ay2 = a.Y + a.H
        let bx2 = b.X + b.W
        let by2 = b.Y + b.H
        a.X < bx2 && ax2 > b.X && a.Y < by2 && ay2 > b.Y

let private defaultToolchains (coreEnabled: bool) (devEnabled: bool) : Toolchain[] =
    [| { Id = "core-cli";    Label = "core-cli";    Enabled = coreEnabled; Cache = Cached }
       { Id = "gcc-clang";   Label = "gcc-clang";   Enabled = devEnabled;  Cache = Cached }
       { Id = "rust";        Label = "rust";        Enabled = devEnabled;  Cache = FetchViaPodman }
       { Id = "python";      Label = "python";      Enabled = coreEnabled; Cache = Cached }
       { Id = "node";        Label = "node";        Enabled = false;       Cache = FetchViaPodman }
       { Id = "go";          Label = "go";          Enabled = false;       Cache = FetchViaPodman }
       { Id = "firefox";     Label = "firefox";     Enabled = false;       Cache = FetchViaPodman }
       { Id = "libreoffice"; Label = "libreoffice"; Enabled = false;       Cache = FetchViaPodman } |]

let enabledToolchainCount (c: Compartment) : int =
    let mutable n = 0
    for i = 0 to c.Toolchains.Length - 1 do
        if c.Toolchains.[i].Enabled then n <- n + 1
    n

let findCompartmentIndex (m: Model) (id: int) : int =
    let mutable found = -1
    let mutable i = 0
    while found < 0 && i < m.Compartments.Length do
        if m.Compartments.[i].Id = id then found <- i
        i <- i + 1
    found

let selectedCompartment (m: Model) : Compartment option =
    let idx = findCompartmentIndex m m.SelectedCompId
    if idx >= 0 then Some m.Compartments.[idx]
    elif m.Compartments.Length > 0 then Some m.Compartments.[0]
    else None

let selectedFlatpak (m: Model) : FlatpakApp option =
    if m.SelectedFlatpakIdx >= 0 && m.SelectedFlatpakIdx < m.Flatpaks.Length then
        Some m.Flatpaks.[m.SelectedFlatpakIdx]
    elif m.Flatpaks.Length > 0 then Some m.Flatpaks.[0]
    else None

let private updateCompartmentAt (arr: Compartment[]) (idx: int) (fn: Compartment -> Compartment) : Compartment[] =
    let out = Array.copy arr
    if idx >= 0 && idx < out.Length then
        out.[idx] <- fn out.[idx]
    out

let private removeAt<'T> (arr: 'T[]) (idx: int) : 'T[] =
    if idx < 0 || idx >= arr.Length then arr
    else
        let n = arr.Length - 1
        if n = 0 then [||]
        else
            let out = Array.zeroCreate<'T> n
            let mutable di = 0
            for i = 0 to arr.Length - 1 do
                if i <> idx then
                    out.[di] <- arr.[i]
                    di <- di + 1
            out

let private appendItem<'T> (arr: 'T[]) (item: 'T) : 'T[] =
    let n = arr.Length
    let out = Array.zeroCreate<'T> (n + 1)
    for i = 0 to n - 1 do
        out.[i] <- arr.[i]
    out.[n] <- item
    out

let private updateFlatpakAt (arr: FlatpakApp[]) (idx: int) (fn: FlatpakApp -> FlatpakApp) : FlatpakApp[] =
    let out = Array.copy arr
    if idx >= 0 && idx < out.Length then
        out.[idx] <- fn out.[idx]
    out

let private defaultProfileId (appId: string) (seqNum: int) : string =
    // Compact deterministic profile id derived from app short name
    let mutable lastDot = -1
    for i = 0 to appId.Length - 1 do
        if appId.[i] = '.' then lastDot <- i
    let shortName =
        if lastDot >= 0 && lastDot + 1 < appId.Length then
            appId.Substring(lastDot + 1, appId.Length - lastDot - 1)
        else appId
    "fp-" + shortName + "-" + string seqNum

let private vfsGrantPresets : string[] =
    [| "/shared/docs"
       "/shared/code"
       "/shared/media"
       "/shared/downloads" |]

let initialModel (winW: int) (winH: int) : Model =
    let comps =
        [| { Id = 1
             Label = "Podman + Flatpak"
             Mode = CoKernel
             Running = true
             Color = Gray
             ForceSsd = true
             ShareNix = true
             Toolchains = defaultToolchains true false
             Net = NetAllowlist
             Audio = false
             Clipboard = false
             VfsGrants = [||] }
           { Id = 2
             Label = "dev-work"
             Mode = Persistent
             Running = true
             Color = Blue
             ForceSsd = true
             ShareNix = true
             Toolchains = defaultToolchains true true
             Net = NetAllowlist
             Audio = true
             Clipboard = true
             VfsGrants =
                [| { Id = 1; Path = "/shared/code"; ReadWrite = true }
                   { Id = 2; Path = "/shared/docs"; ReadWrite = false } |] }
           { Id = 3
             Label = "scratch-browse"
             Mode = Ephemeral
             Running = false
             Color = Green
             ForceSsd = true
             ShareNix = true
             Toolchains =
                [| { Id = "core-cli";    Label = "core-cli";    Enabled = true;  Cache = Cached }
                   { Id = "gcc-clang";   Label = "gcc-clang";   Enabled = false; Cache = Cached }
                   { Id = "rust";        Label = "rust";        Enabled = false; Cache = FetchViaPodman }
                   { Id = "python";      Label = "python";      Enabled = false; Cache = Cached }
                   { Id = "node";        Label = "node";        Enabled = false; Cache = FetchViaPodman }
                   { Id = "go";          Label = "go";          Enabled = false; Cache = FetchViaPodman }
                   { Id = "firefox";     Label = "firefox";     Enabled = true;  Cache = FetchViaPodman }
                   { Id = "libreoffice"; Label = "libreoffice"; Enabled = false; Cache = FetchViaPodman } |]
             Net = NetFull
             Audio = true
             Clipboard = false
             VfsGrants = [| { Id = 3; Path = "/shared/downloads"; ReadWrite = true } |] } |]
    let flatpaks =
        [| { AppId = "org.mozilla.firefox"
             Name = "Firefox"
             ProfileId = "default"
             PortalGrants = 3
             ProfileSeq = 1 }
           { AppId = "org.libreoffice.LibreOffice"
             Name = "LibreOffice"
             ProfileId = "default"
             PortalGrants = 2
             ProfileSeq = 1 }
           { AppId = "org.gimp.GIMP"
             Name = "GIMP"
             ProfileId = "default"
             PortalGrants = 1
             ProfileSeq = 1 } |]
    { WinW = max 320 winW
      WinH = max 240 winH
      ActiveTab = TabCompartments
      Compartments = comps
      SelectedCompId = 2
      CompScroll = 0
      SelectedGrantIdx = 0
      NextCompId = 4
      NextGrantId = 4
      Flatpaks = flatpaks
      SelectedFlatpakIdx = 0
      PortalGrantsOpen = false
      Podman =
        { ServiceLabel = "Podman + Flatpak immutable service"
          ServiceOnline = true
          RunningContainers = 3
          StoppedContainers = 1
          CachedImages = 6
          NixStoreMb = 1420 }
      FocusIndex = 0
      HoverTarget = None
      PressedTarget = None
      StatusText = "Ready"
      StatusOk = true }

// ============================================================================
// Pure Layout & Draw-List Engine (deterministic, non-overlapping >= 480x360)
// ============================================================================

let private drawButton
    (hits: HitBox list)
    (cmds: RenderCmd list)
    (hover: HitTarget option)
    (pressed: HitTarget option)
    (target: HitTarget)
    (r: Rect)
    (isDefault: bool)
    (enabled: bool)
    (fg: int)
    (fontSize: int)
    (label: string)
    : HitBox list * RenderCmd list =
    if r.W <= 0 || r.H <= 0 then hits, cmds
    else
        let isPressed = enabled && pressed = Some target
        let isHovered = enabled && hover = Some target
        let face =
            if not enabled then 0xDCDCDC
            elif isPressed then ColBtnPressed
            elif isHovered then ColBtnHover
            else ColBtnFace
        let outer =
            if not enabled then 0x909090
            elif isPressed || isDefault then ColBtnOuterDefault
            elif isHovered then 0x303030
            else ColBtnOuter
        let tl = if isPressed then ColShadow else ColWhite
        let br = if isPressed then ColWhite else ColShadow
        let textFg = if enabled then fg else ColDisabled
        let off = if isPressed then 1 else 0
        let approxW = label.Length * ((fontSize * 56) / 100)
        let tx = r.X + max 3 ((r.W - approxW) / 2) + off
        let ty = r.Y + (r.H * 66) / 100 + off
        let hb = { Target = target; Rect = r; Label = label; Enabled = enabled }
        let c1 = BevelFrame(r, face, tl, br, outer)
        let c2 = Text(tx, ty, fontSize, isDefault, textFg, label)
        hb :: hits, c2 :: c1 :: cmds

let private drawCheckbox
    (hits: HitBox list)
    (cmds: RenderCmd list)
    (target: HitTarget)
    (r: Rect)
    (checkedVal: bool)
    (locked: bool)
    (focused: bool)
    (fontSize: int)
    (label: string)
    (subText: string)
    : HitBox list * RenderCmd list =
    if r.W <= 0 || r.H <= 0 then hits, cmds
    else
        let boxSz = min 12 (max 8 (r.H - 6))
        let bx = r.X + 2
        let by = r.Y + (r.H - boxSz) / 2
        let boxR = mkRect bx by boxSz boxSz
        let boxFill = if locked then 0xE6E6E6 else ColPaneBg
        let checkCol = if locked then ColDisabled else ColInk
        let textCol = if locked then ColMuted else ColInk
        let tx = bx + boxSz + 5
        let ty = r.Y + (r.H * 68) / 100
        let mutable outCmds = cmds
        if focused && not locked then
            outCmds <- FillRect(r, ColSelectBg) :: outCmds
        outCmds <- SunkenCell(boxR, boxFill) :: outCmds
        if checkedVal then
            outCmds <- FillRect(mkRect (bx + 3) (by + 3) (boxSz - 6) (boxSz - 6), checkCol) :: outCmds
        outCmds <- Text(tx, ty, fontSize, false, textCol, label) :: outCmds
        if subText.Length > 0 then
            let sx = tx + label.Length * ((fontSize * 58) / 100) + 6
            let maxSubW = r.X + r.W - sx - 2
            if maxSubW > 24 then
                let maxChars = maxSubW / 5
                let sCol = if subText = "cached" then ColRunFg else ColWarnFg
                outCmds <- Text(sx, ty, max 8 (fontSize - 1), false, sCol, truncate subText maxChars) :: outCmds
        if locked then
            hits, outCmds
        else
            let hb = { Target = target; Rect = r; Label = label; Enabled = true }
            hb :: hits, outCmds

let private drawRadio
    (hits: HitBox list)
    (cmds: RenderCmd list)
    (target: HitTarget)
    (r: Rect)
    (selected: bool)
    (fontSize: int)
    (label: string)
    : HitBox list * RenderCmd list =
    if r.W <= 0 || r.H <= 0 then hits, cmds
    else
        let boxSz = min 12 (max 8 (r.H - 6))
        let bx = r.X + 2
        let by = r.Y + (r.H - boxSz) / 2
        let cx = bx + boxSz / 2
        let cy = by + boxSz / 2
        let tx = bx + boxSz + 4
        let ty = r.Y + (r.H * 68) / 100
        let mutable outCmds = SunkenCell(mkRect bx by boxSz boxSz, ColPaneBg) :: cmds
        if selected then
            outCmds <- Dot(cx, cy, max 2 (boxSz / 4), ColSelectBorder) :: outCmds
        outCmds <- Text(tx, ty, fontSize, selected, ColInk, label) :: outCmds
        let hb = { Target = target; Rect = r; Label = label; Enabled = true }
        hb :: hits, outCmds

let private drawPill (cmds: RenderCmd list) (r: Rect) (bg: int) (border: int) (fg: int) (fontSize: int) (label: string) : RenderCmd list =
    if r.W <= 4 || r.H <= 4 then cmds
    else
        let inner = mkRect (r.X + 1) (r.Y + 1) (r.W - 2) (r.H - 2)
        let approxW = label.Length * ((fontSize * 58) / 100)
        let tx = r.X + max 3 ((r.W - approxW) / 2)
        let ty = r.Y + (r.H * 70) / 100
        Text(tx, ty, fontSize, true, fg, label)
        :: FillRect(inner, bg)
        :: FillRect(r, border)
        :: cmds

// Total focusable checkboxes on Tab 0: 0 = ShareNix, 1..8 = toolchains, 9 = Audio, 10 = Clipboard
let focusSlotCount = 11

let layoutAndRender (m: Model) : HitBox list * RenderCmd list =
    let w = max 320 m.WinW
    let h = max 240 m.WinH
    let compact = w < 560
    let pad = if compact then 6 else 10
    let headerH = if compact then 32 else 42
    let tabH = if compact then 24 else 28
    let footerH = if compact then 22 else 26
    let footerY = h - footerH

    let mutable hits : HitBox list = []
    let mutable cmds : RenderCmd list = []

    cmds <- Clear ColWinBg :: cmds

    // Header strip
    cmds <- FillRect(mkRect 0 0 w headerH, ColHeaderBg) :: cmds
    cmds <- EtchedHLine(0, headerH - 2, w) :: cmds
    let titleSize = if compact then 12 else 14
    cmds <- Text(pad + 2, (if compact then 21 else 26), titleSize, true, ColInk, "Linux Manager") :: cmds
    let badgeX = pad + (if compact then 104 else 128)
    let badgeW = if compact then 178 else 212
    let badgeH = if compact then 18 else 22
    let badgeY = (headerH - 2 - badgeH) / 2
    if badgeX + badgeW <= w - pad then
        cmds <- SunkenCell(mkRect badgeX badgeY badgeW badgeH, ColBadgeBg) :: cmds
        let bTxt = if compact then "LinuxRun/1 · Tk 8.6" else "LinuxRun/1 · Dinah + Wisp"
        cmds <- Text(badgeX + 8, badgeY + (badgeH * 70) / 100, (if compact then 9 else 10), false, ColText, bTxt) :: cmds

    // Tab strip (3 classic Tk notebook tabs)
    let tabY = headerH + 2
    let tabLabels = [| "Compartments"; "Flatpaks"; "Podman" |]
    let tabWidths =
        if compact then [| 106; 80; 76 |]
        else [| 122; 96; 90 |]
    let mutable tx = pad
    for ti = 0 to 2 do
        let tw = tabWidths.[ti]
        let active = m.ActiveTab = ti
        let th = if active then tabH else tabH - 2
        let ty = if active then tabY else tabY + 2
        let tr = mkRect tx ty tw th
        let fill = if active then ColWinBg else ColTabInactive
        let br = if active then ColWinBg else ColShadow
        let outer = if active then ColBtnOuterDefault else ColBtnOuter
        cmds <- BevelFrame(tr, fill, ColWhite, br, outer) :: cmds
        let fg = if active then ColInk else ColText
        let fs = if compact then 10 else 11
        let approxW = tabLabels.[ti].Length * ((fs * 56) / 100)
        let lx = tx + max 4 ((tw - approxW) / 2)
        cmds <- Text(lx, ty + (th * 66) / 100, fs, active, fg, tabLabels.[ti]) :: cmds
        hits <- { Target = HitTab ti; Rect = tr; Label = tabLabels.[ti]; Enabled = true } :: hits
        tx <- tx + tw + 3

    // Main body area
    let bodyX = pad
    let bodyY = tabY + tabH
    let bodyW = max 100 (w - pad * 2)
    let bodyH = max 60 (footerY - bodyY - 4)
    let bodyBottom = bodyY + bodyH

    // ------------------------------------------------------------------------
    // Tab 0: Compartments
    // ------------------------------------------------------------------------
    if m.ActiveTab = TabCompartments then
        let gap = if compact then 6 else 10
        let leftW = if compact then clampInt 120 192 ((bodyW * 40) / 100) else 270
        let rightX = bodyX + leftW + gap
        let rightW = max 60 (bodyW - leftW - gap)

        // Left pane: scrollable compartment list + 2 rows of action buttons
        let leftRect = mkRect bodyX bodyY leftW bodyH
        cmds <- SunkenPane(leftRect, ColPaneBg) :: cmds
        let lInX = leftRect.X + 2
        let lInY = leftRect.Y + 2
        let lInW = max 0 (leftRect.W - 4)
        let lInH = max 0 (leftRect.H - 4)

        let hdrH = if compact then 18 else 22
        if lInH >= hdrH then
            cmds <- FillRect(mkRect lInX lInY lInW hdrH, ColColHdrBg) :: cmds
            cmds <- FillRect(mkRect lInX (lInY + hdrH - 1) lInW 1, ColColHdrRule) :: cmds
            cmds <- Text(lInX + 6, lInY + (hdrH * 70) / 100, (if compact then 9 else 10), true, ColText, "COMPARTMENTS") :: cmds

        // Action buttons pinned to bottom of left pane
        let btnH = if compact then 22 else 24
        let btnGap = if compact then 3 else 4
        let btnAreaH = btnH * 2 + btnGap + 6
        let btnAreaY = lInY + lInH - btnAreaH
        let listTopY = lInY + hdrH
        let listH = max 0 (btnAreaY - listTopY)

        if listH >= 20 && m.Compartments.Length > 0 then
            let rowH = if compact then 44 else 56
            let maxVisible = max 1 (listH / rowH)
            let maxScroll = max 0 (m.Compartments.Length - maxVisible)
            let scroll = clampInt 0 maxScroll m.CompScroll
            let mutable ry = listTopY
            for i = scroll to m.Compartments.Length - 1 do
                if ry + rowH <= listTopY + listH then
                    let c = m.Compartments.[i]
                    let isSel = c.Id = m.SelectedCompId
                    let rr = mkRect lInX ry lInW rowH
                    if isSel then
                        cmds <- FillRect(rr, ColSelectBg) :: cmds
                        cmds <- FillRect(mkRect lInX ry 3 (rowH - 1), colorHex c.Color) :: cmds
                    else
                        cmds <- FillRect(mkRect lInX ry 3 (rowH - 1), colorHex c.Color) :: cmds
                    cmds <- FillRect(mkRect lInX (ry + rowH - 1) lInW 1, ColRule) :: cmds

                    // Running/stopped dot + swatch + mode badge + label + toolchain count
                    let dotCol = if c.Running then ColRunBorder else ColStopFg
                    cmds <- Dot(lInX + 12, ry + 13, 4, dotCol) :: cmds
                    let swR = mkRect (lInX + 20) (ry + 8) 10 10
                    cmds <- Swatch(swR, colorHex c.Color, false) :: cmds
                    let badgeW = if compact then 50 else 56
                    let badgeR = mkRect (lInX + 34) (ry + 5) badgeW 15
                    let bBg =
                        match c.Mode with
                        | CoKernel -> 0xE5E7EB
                        | Persistent -> ColRunBg
                        | Ephemeral -> ColWarnBg
                    let bFg =
                        match c.Mode with
                        | CoKernel -> ColText
                        | Persistent -> ColRunFg
                        | Ephemeral -> ColWarnFg
                    cmds <- drawPill cmds badgeR bBg ColBtnOuter bFg 8 (modeBadge c.Mode)
                    let maxLbl = max 6 ((lInW - 16) / 6)
                    let lblY = ry + (if compact then 30 else 36)
                    cmds <- Text(lInX + 10, lblY, (if compact then 10 else 11), isSel, ColInk, truncate c.Label maxLbl) :: cmds
                    let nixCnt = enabledToolchainCount c
                    let subTxt = string nixCnt + " nix"
                    if not compact then
                        cmds <- Text(lInX + 10, ry + 50, 9, false, ColMuted, subTxt) :: cmds
                    elif lInW >= 150 then
                        cmds <- Text(lInX + lInW - 36, ry + 16, 8, false, ColMuted, subTxt) :: cmds
                    hits <- { Target = HitCompartmentRow c.Id; Rect = rr; Label = c.Label; Enabled = true } :: hits
                ry <- ry + rowH

        // Bottom button bar inside left pane
        if btnAreaH <= lInH then
            let bPad = 3
            let bBarW = max 0 (lInW - bPad * 2)
            cmds <- FillRect(mkRect lInX btnAreaY lInW btnAreaH, ColHeaderBg) :: cmds
            cmds <- EtchedHLine(lInX, btnAreaY, lInW) :: cmds
            let r1y = btnAreaY + 3
            let r2y = r1y + btnH + btnGap
            let halfW = max 0 ((bBarW - btnGap) / 2)
            let pLbl = if compact then "+ Persist" else "+ Persistent"
            let eLbl = if compact then "+ Ephem" else "+ Ephemeral"
            let bFs = if compact then 9 else 10
            let h1, c1 = drawButton hits cmds m.HoverTarget m.PressedTarget HitCreatePersistent (mkRect (lInX + bPad) r1y halfW btnH) true true ColInk bFs pLbl
            let h2, c2 = drawButton h1 c1 m.HoverTarget m.PressedTarget HitCreateEphemeral (mkRect (lInX + bPad + halfW + btnGap) r1y (bBarW - halfW - btnGap) btnH) false true ColInk bFs eLbl
            hits <- h2
            cmds <- c2

            let selOpt = selectedCompartment m
            let isCoKernel =
                match selOpt with
                | Some c -> c.Mode = CoKernel
                | None -> true
            let isPersistent =
                match selOpt with
                | Some c -> c.Mode = Persistent
                | None -> false
            let isRunning =
                match selOpt with
                | Some c -> c.Running
                | None -> false

            let thirdW = max 0 ((bBarW - btnGap * 2) / 3)
            let startLbl = if isRunning then "Stop" else "Start"
            let rollLbl = if compact then "Rollbk" else "Rollback"
            let delLbl = if compact then "Del" else "Delete"
            let x1 = lInX + bPad
            let x2 = x1 + thirdW + btnGap
            let x3 = x2 + thirdW + btnGap
            let w3 = max 0 (bBarW - thirdW * 2 - btnGap * 2)
            let h3, c3 = drawButton hits cmds m.HoverTarget m.PressedTarget HitStartStop (mkRect x1 r2y thirdW btnH) false (not isCoKernel && selOpt.IsSome) ColInk bFs startLbl
            let h4, c4 = drawButton h3 c3 m.HoverTarget m.PressedTarget HitRollback (mkRect x2 r2y thirdW btnH) false isPersistent ColInk bFs rollLbl
            let h5, c5 = drawButton h4 c4 m.HoverTarget m.PressedTarget HitDelete (mkRect x3 r2y w3 btnH) false (not isCoKernel && selOpt.IsSome) ColDangerFg bFs delLbl
            hits <- h5
            cmds <- c5

        // Right pane: Profile & Capabilities editor for selected compartment
        let rightRect = mkRect rightX bodyY rightW bodyH
        cmds <- SunkenPane(rightRect, ColPaneBg) :: cmds
        let rInX = rightRect.X + 2
        let rInY = rightRect.Y + 2
        let rInW = max 0 (rightRect.W - 4)
        let rInH = max 0 (rightRect.H - 4)
        let rBottom = rInY + rInH

        let rHdrH = if compact then 18 else 22
        if rInH >= rHdrH then
            cmds <- FillRect(mkRect rInX rInY rInW rHdrH, ColColHdrBg) :: cmds
            cmds <- FillRect(mkRect rInX (rInY + rHdrH - 1) rInW 1, ColColHdrRule) :: cmds
            cmds <- Text(rInX + 8, rInY + (rHdrH * 70) / 100, (if compact then 9 else 10), true, ColText, "PROFILE & CAPABILITIES") :: cmds

        match selectedCompartment m with
        | None ->
            if rInH > rHdrH + 24 then
                cmds <- Text(rInX + 10, rInY + rHdrH + 20, 11, false, ColMuted, "No compartment selected.") :: cmds
        | Some comp ->
            let pX = rInX + (if compact then 4 else 8)
            let pW = max 0 (rInW - (if compact then 8 else 16))
            let mutable cy = rInY + rHdrH + (if compact then 3 else 6)

            // Section 1: Title-bar label + Color swatches + Force SSD locked ON
            let lblH = if compact then 16 else 20
            if cy + lblH <= rBottom then
                let titleTxt = comp.Label + "  [" + modeBadge comp.Mode + "]"
                cmds <- Text(pX, cy + (lblH * 70) / 100, (if compact then 10 else 12), true, ColInk, truncate titleTxt (max 10 (pW / 6))) :: cmds
                cy <- cy + lblH + 2

            let swRowH = if compact then 20 else 24
            if cy + swRowH <= rBottom then
                let swSz = if compact then 17 else 22
                let swGap = if compact then 3 else 5
                let mutable sx = pX
                for ci = 0 to allColors.Length - 1 do
                    let col = allColors.[ci]
                    let swR = mkRect sx (cy + (swRowH - swSz) / 2) swSz swSz
                    if swR.X + swR.W <= pX + pW then
                        cmds <- Swatch(swR, colorHex col, comp.Color = col) :: cmds
                        hits <- { Target = HitColorSwatch col; Rect = swR; Label = colorName col; Enabled = true } :: hits
                    sx <- sx + swSz + swGap
                let ssdW = if compact then 66 else 126
                let ssdX = pX + pW - ssdW
                if ssdX > sx + 2 then
                    let ssdLbl = if compact then "SSD: ON" else "Force SSD: ON (locked)"
                    let ssdR = mkRect ssdX (cy + 2) ssdW (swRowH - 4)
                    cmds <- drawPill cmds ssdR ColRunBg ColRunBorder ColRunFg (if compact then 8 else 9) ssdLbl
                cy <- cy + swRowH + (if compact then 3 else 6)

            if cy + 2 <= rBottom then
                cmds <- EtchedHLine(pX, cy, pW) :: cmds
                cy <- cy + (if compact then 3 else 6)

            // Section 2: Shared /nix/store + Apply/Sync + 8 Nix toolchains (2 cols x 4 rows)
            let nixHdrH = if compact then 20 else 24
            if cy + nixHdrH <= rBottom then
                let syncW = if compact then 80 else 104
                let syncX = pX + pW - syncW
                let shareW = max 0 (syncX - pX - 4)
                let hS, cS = drawCheckbox hits cmds HitShareNix (mkRect pX cy shareW nixHdrH) comp.ShareNix false (m.FocusIndex = 0) (if compact then 9 else 10) "Shared /nix/store" ""
                let hA, cA = drawButton hS cS m.HoverTarget m.PressedTarget HitSyncNix (mkRect syncX cy syncW nixHdrH) true true ColInk (if compact then 9 else 10) "Apply / Sync"
                hits <- hA
                cmds <- cA
                cy <- cy + nixHdrH + (if compact then 2 else 4)

            let tcRowH = if compact then 19 else 24
            let tcGap = if compact then 4 else 8
            let tcColW = max 0 ((pW - tcGap) / 2)
            for ri = 0 to 3 do
                if cy + tcRowH <= rBottom then
                    for ci = 0 to 1 do
                        let idx = ri * 2 + ci
                        if idx < comp.Toolchains.Length then
                            let tc = comp.Toolchains.[idx]
                            let tx = pX + ci * (tcColW + tcGap)
                            let cacheLbl =
                                match tc.Cache with
                                | Cached -> "cached"
                                | FetchViaPodman -> if compact then "fetch" else "fetch via Podman"
                            let hT, cT = drawCheckbox hits cmds (HitToolchain tc.Id) (mkRect tx cy tcColW tcRowH) tc.Enabled false (m.FocusIndex = 1 + idx) (if compact then 9 else 10) tc.Label cacheLbl
                            hits <- hT
                            cmds <- cT
                    cy <- cy + tcRowH + (if compact then 1 else 2)

            if cy + 2 <= rBottom then
                cmds <- EtchedHLine(pX, cy, pW) :: cmds
                cy <- cy + (if compact then 3 else 6)

            // Section 3: Network radio (Off / Allowlist / Full) + Audio & Clipboard checkboxes
            let capRowH = if compact then 19 else 24
            if compact then
                if cy + capRowH <= rBottom then
                    let rw = max 0 ((pW - 32) / 3)
                    cmds <- Text(pX, cy + 13, 9, true, ColText, "Net:") :: cmds
                    let mutable rx = pX + 28
                    let hN1, cN1 = drawRadio hits cmds (HitNetPolicy NetOff) (mkRect rx cy (max 0 (rw - 10)) capRowH) (comp.Net = NetOff) 9 "Off"
                    rx <- rx + max 0 (rw - 10) + 4
                    let hN2, cN2 = drawRadio hN1 cN1 (HitNetPolicy NetAllowlist) (mkRect rx cy (rw + 10) capRowH) (comp.Net = NetAllowlist) 9 "Allowlist"
                    rx <- rx + rw + 14
                    let hN3, cN3 = drawRadio hN2 cN2 (HitNetPolicy NetFull) (mkRect rx cy (max 0 (pX + pW - rx)) capRowH) (comp.Net = NetFull) 9 "Full"
                    hits <- hN3
                    cmds <- cN3
                    cy <- cy + capRowH + 2
                if cy + capRowH <= rBottom then
                    let hw = max 0 ((pW - 6) / 2)
                    let hAu, cAu = drawCheckbox hits cmds HitAudio (mkRect pX cy hw capRowH) comp.Audio false (m.FocusIndex = 9) 9 "Audio" ""
                    let hCb, cCb = drawCheckbox hAu cAu HitClipboard (mkRect (pX + hw + 6) cy hw capRowH) comp.Clipboard false (m.FocusIndex = 10) 9 "Clipboard" ""
                    hits <- hCb
                    cmds <- cCb
                    cy <- cy + capRowH + 3
            else
                if cy + capRowH <= rBottom then
                    cmds <- Text(pX, cy + 16, 10, true, ColText, "Net:") :: cmds
                    let mutable rx = pX + 32
                    let hN1, cN1 = drawRadio hits cmds (HitNetPolicy NetOff) (mkRect rx cy 50 capRowH) (comp.Net = NetOff) 10 "Off"
                    rx <- rx + 52
                    let hN2, cN2 = drawRadio hN1 cN1 (HitNetPolicy NetAllowlist) (mkRect rx cy 82 capRowH) (comp.Net = NetAllowlist) 10 "Allowlist"
                    rx <- rx + 84
                    let hN3, cN3 = drawRadio hN2 cN2 (HitNetPolicy NetFull) (mkRect rx cy 54 capRowH) (comp.Net = NetFull) 10 "Full"
                    rx <- rx + 66
                    let hAu, cAu = drawCheckbox hN3 cN3 HitAudio (mkRect rx cy 68 capRowH) comp.Audio false (m.FocusIndex = 9) 10 "Audio" ""
                    rx <- rx + 72
                    let hCb, cCb = drawCheckbox hAu cAu HitClipboard (mkRect rx cy (max 0 (pX + pW - rx)) capRowH) comp.Clipboard false (m.FocusIndex = 10) 10 "Clipboard" ""
                    hits <- hCb
                    cmds <- cCb
                    cy <- cy + capRowH + 6

            if cy + 2 <= rBottom then
                cmds <- EtchedHLine(pX, cy, pW) :: cmds
                cy <- cy + (if compact then 3 else 6)

            // Section 4: VfsScope Folder Grants list + + Grant / Revoke buttons
            let vfsHdrH = if compact then 20 else 24
            if cy + vfsHdrH <= rBottom then
                let gBtnW = if compact then 58 else 72
                let rBtnX = pX + pW - gBtnW
                let gBtnX = rBtnX - gBtnW - 4
                let lblTxt = if compact then "VFS Grants" else "VfsScope Folder Grants"
                cmds <- Text(pX, cy + (vfsHdrH * 70) / 100, (if compact then 9 else 10), true, ColText, lblTxt) :: cmds
                let hasGrants = comp.VfsGrants.Length > 0
                let hG, cG = drawButton hits cmds m.HoverTarget m.PressedTarget HitGrantVfs (mkRect gBtnX cy gBtnW vfsHdrH) false true ColInk (if compact then 9 else 10) "+ Grant"
                let hR, cR = drawButton hG cG m.HoverTarget m.PressedTarget HitRevokeVfs (mkRect rBtnX cy gBtnW vfsHdrH) false hasGrants ColDangerFg (if compact then 9 else 10) "Revoke"
                hits <- hR
                cmds <- cR
                cy <- cy + vfsHdrH + 3

            let grantRowH = if compact then 17 else 22
            if comp.VfsGrants.Length = 0 then
                if cy + grantRowH <= rBottom then
                    cmds <- Text(pX + 4, cy + (grantRowH * 70) / 100, (if compact then 9 else 10), false, ColMuted, "(no folder grants)") :: cmds
            else
                let selIdx = clampInt 0 (comp.VfsGrants.Length - 1) m.SelectedGrantIdx
                let mutable gy = cy
                for gi = 0 to comp.VfsGrants.Length - 1 do
                    if gy + grantRowH <= rBottom then
                        let g = comp.VfsGrants.[gi]
                        let gr = mkRect pX gy pW grantRowH
                        if gi = selIdx then
                            cmds <- FillRect(gr, ColSelectBg) :: cmds
                        cmds <- FillRect(mkRect pX (gy + grantRowH - 1) pW 1, ColRule) :: cmds
                        let rwTag = if g.ReadWrite then "rw" else "ro"
                        let line = g.Path + "  [" + rwTag + "]"
                        cmds <- Text(pX + 6, gy + (grantRowH * 72) / 100, (if compact then 9 else 10), (gi = selIdx), ColInk, truncate line (max 10 (pW / 6))) :: cmds
                        hits <- { Target = HitVfsGrantRow gi; Rect = gr; Label = g.Path; Enabled = true } :: hits
                    gy <- gy + grantRowH

    // ------------------------------------------------------------------------
    // Tab 1: Flatpaks (zero-fuss app list)
    // ------------------------------------------------------------------------
    elif m.ActiveTab = TabFlatpaks then
        let paneR = mkRect bodyX bodyY bodyW bodyH
        cmds <- SunkenPane(paneR, ColPaneBg) :: cmds
        let inX = paneR.X + 2
        let inY = paneR.Y + 2
        let inW = max 0 (paneR.W - 4)
        let inH = max 0 (paneR.H - 4)

        let colHdrH = if compact then 18 else 22
        if inH >= colHdrH then
            cmds <- FillRect(mkRect inX inY inW colHdrH, ColColHdrBg) :: cmds
            cmds <- FillRect(mkRect inX (inY + colHdrH - 1) inW 1, ColColHdrRule) :: cmds
            let hdrTxt = if compact then "APP · PROFILE · PORTALS" else "APPLICATION · APP ID · ACTIVE PROFILE · PORTAL GRANTS"
            cmds <- Text(inX + 10, inY + (colHdrH * 70) / 100, (if compact then 9 else 10), true, ColText, hdrTxt) :: cmds

        let toolbarH = if compact then 32 else 36
        let toolbarY = inY + inH - toolbarH
        let drawerH = if m.PortalGrantsOpen then (if compact then 44 else 54) else 0
        let listTopY = inY + colHdrH
        let listBottomY = toolbarY - drawerH
        let rowH = if compact then 46 else 56
        let mutable ry = listTopY

        for fi = 0 to m.Flatpaks.Length - 1 do
            if ry + rowH <= listBottomY then
                let app = m.Flatpaks.[fi]
                let isSel = fi = m.SelectedFlatpakIdx
                let rr = mkRect inX ry inW rowH
                if isSel then
                    cmds <- FillRect(rr, ColSelectBg) :: cmds
                    cmds <- FillRect(mkRect inX ry 3 (rowH - 1), ColSelectBorder) :: cmds
                cmds <- FillRect(mkRect inX (ry + rowH - 1) inW 1, ColRule) :: cmds
                cmds <- Text(inX + 12, ry + (if compact then 18 else 22), (if compact then 11 else 13), true, ColInk, app.Name) :: cmds
                let sub = app.AppId + "  ·  " + app.ProfileId
                cmds <- Text(inX + 12, ry + (if compact then 34 else 40), (if compact then 9 else 10), false, ColMuted, truncate sub (max 14 ((inW - 110) / 6))) :: cmds
                let pW = if compact then 82 else 98
                let pR = mkRect (inX + inW - pW - 10) (ry + (rowH - 18) / 2) pW 18
                cmds <- drawPill cmds pR ColBadgeBg ColBtnOuter ColText 9 (string app.PortalGrants + " portals")
                hits <- { Target = HitFlatpakRow fi; Rect = rr; Label = app.Name; Enabled = true } :: hits
            ry <- ry + rowH

        if m.PortalGrantsOpen && drawerH > 0 then
            let drR = mkRect inX listBottomY inW drawerH
            cmds <- SunkenCell(drR, ColLogBg) :: cmds
            match selectedFlatpak m with
            | Some app ->
                let line1 = "Portal Grants · " + app.Name + " (" + app.ProfileId + ")"
                let line2 = string app.PortalGrants + " active portal(s): xdg-document, xdg-clipboard, audio"
                cmds <- Text(inX + 10, listBottomY + 18, (if compact then 9 else 10), true, ColLogFg, truncate line1 (max 12 (inW / 6))) :: cmds
                cmds <- Text(inX + 10, listBottomY + (if compact then 34 else 38), (if compact then 9 else 10), false, ColMuted, truncate line2 (max 12 (inW / 6))) :: cmds
            | None -> ()

        // Flatpak action toolbar
        if toolbarH <= inH then
            cmds <- FillRect(mkRect inX toolbarY inW toolbarH, ColHeaderBg) :: cmds
            cmds <- EtchedHLine(inX, toolbarY, inW) :: cmds
            let btnGap = if compact then 4 else 8
            let btnH = if compact then 24 else 26
            let by = toolbarY + (toolbarH - btnH) / 2
            let bw = max 0 ((inW - 12 - btnGap * 3) / 4)
            let bFs = if compact then 9 else 10
            let hasApp = (selectedFlatpak m).IsSome
            let x0 = inX + 6
            let h1, c1 = drawButton hits cmds m.HoverTarget m.PressedTarget HitFlatpakLaunch (mkRect x0 by bw btnH) true hasApp ColInk bFs "Launch"
            let h2, c2 = drawButton h1 c1 m.HoverTarget m.PressedTarget HitFlatpakNewProfile (mkRect (x0 + bw + btnGap) by bw btnH) false hasApp ColInk bFs "New Profile"
            let h3, c3 = drawButton h2 c2 m.HoverTarget m.PressedTarget HitFlatpakResetProfile (mkRect (x0 + (bw + btnGap) * 2) by bw btnH) false hasApp ColDangerFg bFs "Reset Profile"
            let h4, c4 = drawButton h3 c3 m.HoverTarget m.PressedTarget HitFlatpakPortalGrants (mkRect (x0 + (bw + btnGap) * 3) by (max 0 (inW - 12 - (bw + btnGap) * 3)) btnH) false hasApp ColInk bFs "Portal Grants"
            hits <- h4
            cmds <- c4

    // ------------------------------------------------------------------------
    // Tab 2: Podman (co-kernel status bar + summary + Open Containers/1)
    // ------------------------------------------------------------------------
    else
        let paneR = mkRect bodyX bodyY bodyW bodyH
        cmds <- SunkenPane(paneR, ColPaneBg) :: cmds
        let inX = paneR.X + 2
        let inY = paneR.Y + 2
        let inW = max 0 (paneR.W - 4)
        let inH = max 0 (paneR.H - 4)
        let padI = if compact then 8 else 14
        let mutY = inY + padI

        // Co-kernel status bar
        let barH = if compact then 32 else 36
        if mutY + barH <= inY + inH then
            let barR = mkRect (inX + padI) mutY (max 0 (inW - padI * 2)) barH
            let barBg = if m.Podman.ServiceOnline then ColRunBg else ColStopBg
            let dotCol = if m.Podman.ServiceOnline then ColRunBorder else ColStopFg
            cmds <- SunkenCell(barR, barBg) :: cmds
            cmds <- Dot(barR.X + 14, barR.Y + barH / 2, 5, dotCol) :: cmds
            cmds <- Text(barR.X + 26, barR.Y + (barH * 64) / 100, (if compact then 10 else 12), true, (if m.Podman.ServiceOnline then ColRunFg else ColStopFg), truncate m.Podman.ServiceLabel (max 14 ((barR.W - 36) / 6))) :: cmds

        // Quick container summary (4 sunken stat cells in a 2x2 grid)
        let cardGap = if compact then 6 else 10
        let gridY = mutY + barH + padI
        let gridW = max 0 (inW - padI * 2)
        let cardW = max 0 ((gridW - cardGap) / 2)
        let cardH = if compact then 48 else 64
        let stats =
            [| ("RUNNING", string m.Podman.RunningContainers, ColRunFg)
               ("STOPPED", string m.Podman.StoppedContainers, ColStopFg)
               ("IMAGES", string m.Podman.CachedImages, ColInk)
               ("/NIX/STORE", string m.Podman.NixStoreMb + " MB", ColText) |]
        for si = 0 to 3 do
            let col = si % 2
            let row = si / 2
            let cx = inX + padI + col * (cardW + cardGap)
            let cy = gridY + row * (cardH + cardGap)
            if cy + cardH <= inY + inH - 42 then
                let cr = mkRect cx cy cardW cardH
                let (lbl, valTxt, valCol) = stats.[si]
                cmds <- SunkenCell(cr, ColLogBg) :: cmds
                cmds <- Text(cx + 10, cy + (if compact then 16 else 20), 9, true, ColMuted, lbl) :: cmds
                cmds <- Text(cx + 10, cy + (if compact then 36 else 46), (if compact then 14 else 18), true, valCol, valTxt) :: cmds

        // Prominent Open Containers/1 button
        let btnW = min 220 (max 120 (inW - padI * 2))
        let btnH = 30
        let btnX = inX + padI
        let btnY = inY + inH - padI - btnH
        if btnY >= gridY then
            let hO, cO = drawButton hits cmds m.HoverTarget m.PressedTarget HitOpenContainers (mkRect btnX btnY btnW btnH) true true ColInk (if compact then 10 else 11) "Open Containers/1"
            hits <- hO
            cmds <- cO

    // Classic sunken footer status bar
    cmds <- FillRect(mkRect 0 footerY w footerH, ColWinBg) :: cmds
    cmds <- EtchedHLine(0, footerY, w) :: cmds
    let cellY = footerY + 4
    let cellH = footerH - 7
    let rightCellW = if compact then 154 else 210
    let leftCellW = max 60 (w - rightCellW - 12)
    cmds <- SunkenCell(mkRect 4 cellY leftCellW cellH, ColWinBg) :: cmds
    let hint = if compact then "1/2/3 tabs · ↑↓ · Space" else "1/2/3 tabs · Up/Down select · Enter start/launch · Space toggle"
    cmds <- Text(10, cellY + (cellH * 72) / 100, (if compact then 9 else 10), false, ColText, truncate hint (max 10 (leftCellW / 6))) :: cmds
    let rx = 4 + leftCellW + 4
    cmds <- SunkenCell(mkRect rx cellY rightCellW cellH, ColWinBg) :: cmds
    let stCol = if m.StatusOk then ColRunFg else ColStopFg
    cmds <- Text(rx + 8, cellY + (cellH * 72) / 100, (if compact then 9 else 10), true, stCol, truncate m.StatusText (max 10 (rightCellW / 6))) :: cmds

    List.rev hits, List.rev cmds

let hitBoxes (m: Model) : HitBox list =
    let (hits, _) = layoutAndRender m
    hits

let renderCommands (m: Model) : RenderCmd list =
    let (_, cmds) = layoutAndRender m
    cmds

let hitTest (m: Model) (x: int) (y: int) : HitBox option =
    let hits = hitBoxes m
    // Later-drawn hits take priority if anything overlaps; hits is in draw order.
    let rec findLast (xs: HitBox list) (acc: HitBox option) : HitBox option =
        match xs with
        | [] -> acc
        | h :: rest ->
            if pointInRect h.Rect x y then findLast rest (Some h)
            else findLast rest acc
    findLast hits None

// ============================================================================
// Pure State Transitions & Action Emitter
// ============================================================================

let private toggleFocusSlot (m: Model) : Model * UiAction list =
    match selectedCompartment m with
    | None -> m, []
    | Some comp ->
        let idx = findCompartmentIndex m comp.Id
        if m.FocusIndex = 0 then
            let nextVal = not comp.ShareNix
            let comps = updateCompartmentAt m.Compartments idx (fun c -> { c with ShareNix = nextVal })
            { m with Compartments = comps; StatusText = (if nextVal then "Shared /nix/store on" else "Shared /nix/store off"); StatusOk = true },
            [ ToggleShareNix(comp.Id, nextVal) ]
        elif m.FocusIndex >= 1 && m.FocusIndex <= 8 then
            let ti = m.FocusIndex - 1
            if ti < comp.Toolchains.Length then
                let tc = comp.Toolchains.[ti]
                let nextVal = not tc.Enabled
                let newTcs = Array.copy comp.Toolchains
                newTcs.[ti] <- { tc with Enabled = nextVal }
                let comps = updateCompartmentAt m.Compartments idx (fun c -> { c with Toolchains = newTcs })
                { m with Compartments = comps; StatusText = tc.Label + (if nextVal then " enabled" else " disabled"); StatusOk = true },
                [ ToggleToolchain(comp.Id, tc.Id, nextVal) ]
            else m, []
        elif m.FocusIndex = 9 then
            let nextVal = not comp.Audio
            let comps = updateCompartmentAt m.Compartments idx (fun c -> { c with Audio = nextVal })
            { m with Compartments = comps; StatusText = (if nextVal then "Audio on" else "Audio off"); StatusOk = true },
            [ ToggleAudio(comp.Id, nextVal) ]
        elif m.FocusIndex = 10 then
            let nextVal = not comp.Clipboard
            let comps = updateCompartmentAt m.Compartments idx (fun c -> { c with Clipboard = nextVal })
            { m with Compartments = comps; StatusText = (if nextVal then "Clipboard on" else "Clipboard off"); StatusOk = true },
            [ ToggleClipboard(comp.Id, nextVal) ]
        else m, []

let private applyTarget (m: Model) (target: HitTarget) : Model * UiAction list =
    match target with
    | HitTab t ->
        let nt = clampInt TabCompartments TabPodman t
        let lbl =
            if nt = TabCompartments then "Compartments"
            elif nt = TabFlatpaks then "Flatpaks"
            else "Podman"
        { m with ActiveTab = nt; StatusText = lbl; StatusOk = true }, []

    | HitCompartmentRow id ->
        if findCompartmentIndex m id >= 0 then
            { m with SelectedCompId = id; SelectedGrantIdx = 0; StatusText = "Selected #" + string id; StatusOk = true }, []
        else m, []

    | HitCreatePersistent ->
        let id = m.NextCompId
        let nc =
            { Id = id
              Label = "persist-" + string id
              Mode = Persistent
              Running = false
              Color = Blue
              ForceSsd = true
              ShareNix = true
              Toolchains = defaultToolchains true false
              Net = NetAllowlist
              Audio = false
              Clipboard = false
              VfsGrants = [||] }
        let comps = appendItem m.Compartments nc
        { m with Compartments = comps; SelectedCompId = id; SelectedGrantIdx = 0; NextCompId = id + 1; StatusText = "Created " + nc.Label; StatusOk = true },
        [ CreatePersistent ]

    | HitCreateEphemeral ->
        let id = m.NextCompId
        let nc =
            { Id = id
              Label = "ephem-" + string id
              Mode = Ephemeral
              Running = false
              Color = Orange
              ForceSsd = true
              ShareNix = true
              Toolchains = defaultToolchains true false
              Net = NetOff
              Audio = false
              Clipboard = false
              VfsGrants = [||] }
        let comps = appendItem m.Compartments nc
        { m with Compartments = comps; SelectedCompId = id; SelectedGrantIdx = 0; NextCompId = id + 1; StatusText = "Created " + nc.Label; StatusOk = true },
        [ CreateEphemeral ]

    | HitStartStop ->
        match selectedCompartment m with
        | None -> m, []
        | Some comp ->
            if comp.Mode = CoKernel then
                { m with StatusText = "System Linux is protected"; StatusOk = false }, []
            else
                let idx = findCompartmentIndex m comp.Id
                let nextRun = not comp.Running
                let comps = updateCompartmentAt m.Compartments idx (fun c -> { c with Running = nextRun })
                let act = if nextRun then StartCompartment comp.Id else StopCompartment comp.Id
                let msg = (if nextRun then "Started " else "Stopped ") + comp.Label
                { m with Compartments = comps; StatusText = msg; StatusOk = true }, [ act ]

    | HitRollback ->
        match selectedCompartment m with
        | None -> m, []
        | Some comp ->
            if comp.Mode <> Persistent then
                { m with StatusText = "Rollback: persistent only"; StatusOk = false }, []
            else
                { m with StatusText = "Rollback " + comp.Label; StatusOk = true },
                [ RollbackCompartment comp.Id ]

    | HitDelete ->
        match selectedCompartment m with
        | None -> m, []
        | Some comp ->
            if comp.Mode = CoKernel then
                { m with StatusText = "Cannot delete System Linux"; StatusOk = false }, []
            else
                let idx = findCompartmentIndex m comp.Id
                let comps = removeAt m.Compartments idx
                let nextSel =
                    if comps.Length = 0 then 0
                    elif idx < comps.Length then comps.[idx].Id
                    else comps.[comps.Length - 1].Id
                { m with Compartments = comps; SelectedCompId = nextSel; SelectedGrantIdx = 0; StatusText = "Deleted " + comp.Label; StatusOk = true },
                [ DeleteCompartment comp.Id ]

    | HitColorSwatch col ->
        match selectedCompartment m with
        | None -> m, []
        | Some comp ->
            let idx = findCompartmentIndex m comp.Id
            let comps = updateCompartmentAt m.Compartments idx (fun c -> { c with Color = col })
            { m with Compartments = comps; StatusText = "Color: " + colorName col; StatusOk = true },
            [ SetMarkingColor(comp.Id, col) ]

    | HitShareNix ->
        match selectedCompartment m with
        | None -> m, []
        | Some comp ->
            let idx = findCompartmentIndex m comp.Id
            let nextVal = not comp.ShareNix
            let comps = updateCompartmentAt m.Compartments idx (fun c -> { c with ShareNix = nextVal })
            { m with Compartments = comps; FocusIndex = 0; StatusText = (if nextVal then "Shared /nix/store on" else "Shared /nix/store off"); StatusOk = true },
            [ ToggleShareNix(comp.Id, nextVal) ]

    | HitToolchain tcId ->
        match selectedCompartment m with
        | None -> m, []
        | Some comp ->
            let idx = findCompartmentIndex m comp.Id
            let mutable found = -1
            for i = 0 to comp.Toolchains.Length - 1 do
                if comp.Toolchains.[i].Id = tcId then found <- i
            if found < 0 then m, []
            else
                let tc = comp.Toolchains.[found]
                let nextVal = not tc.Enabled
                let newTcs = Array.copy comp.Toolchains
                newTcs.[found] <- { tc with Enabled = nextVal }
                let comps = updateCompartmentAt m.Compartments idx (fun c -> { c with Toolchains = newTcs })
                { m with Compartments = comps; FocusIndex = 1 + found; StatusText = tc.Label + (if nextVal then " enabled" else " disabled"); StatusOk = true },
                [ ToggleToolchain(comp.Id, tc.Id, nextVal) ]

    | HitSyncNix ->
        match selectedCompartment m with
        | None -> m, []
        | Some comp ->
            let idx = findCompartmentIndex m comp.Id
            let newTcs = Array.copy comp.Toolchains
            let mutable fetched = 0
            for i = 0 to newTcs.Length - 1 do
                if newTcs.[i].Enabled && newTcs.[i].Cache = FetchViaPodman then
                    newTcs.[i] <- { newTcs.[i] with Cache = Cached }
                    fetched <- fetched + 1
            let comps = updateCompartmentAt m.Compartments idx (fun c -> { c with Toolchains = newTcs })
            let msg = if fetched > 0 then "Synced " + string fetched + " closure(s)" else "Closures up to date"
            { m with Compartments = comps; StatusText = msg; StatusOk = true },
            [ SyncNixClosures comp.Id ]

    | HitNetPolicy pol ->
        match selectedCompartment m with
        | None -> m, []
        | Some comp ->
            let idx = findCompartmentIndex m comp.Id
            let comps = updateCompartmentAt m.Compartments idx (fun c -> { c with Net = pol })
            { m with Compartments = comps; StatusText = "Network: " + netPolicyName pol; StatusOk = true },
            [ SetNetPolicy(comp.Id, pol) ]

    | HitAudio ->
        match selectedCompartment m with
        | None -> m, []
        | Some comp ->
            let idx = findCompartmentIndex m comp.Id
            let nextVal = not comp.Audio
            let comps = updateCompartmentAt m.Compartments idx (fun c -> { c with Audio = nextVal })
            { m with Compartments = comps; FocusIndex = 9; StatusText = (if nextVal then "Audio on" else "Audio off"); StatusOk = true },
            [ ToggleAudio(comp.Id, nextVal) ]

    | HitClipboard ->
        match selectedCompartment m with
        | None -> m, []
        | Some comp ->
            let idx = findCompartmentIndex m comp.Id
            let nextVal = not comp.Clipboard
            let comps = updateCompartmentAt m.Compartments idx (fun c -> { c with Clipboard = nextVal })
            { m with Compartments = comps; FocusIndex = 10; StatusText = (if nextVal then "Clipboard on" else "Clipboard off"); StatusOk = true },
            [ ToggleClipboard(comp.Id, nextVal) ]

    | HitVfsGrantRow gi ->
        { m with SelectedGrantIdx = max 0 gi; StatusOk = true }, []

    | HitGrantVfs ->
        match selectedCompartment m with
        | None -> m, []
        | Some comp ->
            let idx = findCompartmentIndex m comp.Id
            let gid = m.NextGrantId
            let path = vfsGrantPresets.[comp.VfsGrants.Length % vfsGrantPresets.Length]
            let newGrant = { Id = gid; Path = path; ReadWrite = true }
            let newGrants = appendItem comp.VfsGrants newGrant
            let comps = updateCompartmentAt m.Compartments idx (fun c -> { c with VfsGrants = newGrants })
            { m with Compartments = comps; NextGrantId = gid + 1; SelectedGrantIdx = newGrants.Length - 1; StatusText = "Granted " + path; StatusOk = true },
            [ GrantVfs(comp.Id, path, true) ]

    | HitRevokeVfs ->
        match selectedCompartment m with
        | None -> m, []
        | Some comp ->
            if comp.VfsGrants.Length = 0 then
                { m with StatusText = "No grants to revoke"; StatusOk = false }, []
            else
                let idx = findCompartmentIndex m comp.Id
                let gi = clampInt 0 (comp.VfsGrants.Length - 1) m.SelectedGrantIdx
                let targetGrant = comp.VfsGrants.[gi]
                let newGrants = removeAt comp.VfsGrants gi
                let comps = updateCompartmentAt m.Compartments idx (fun c -> { c with VfsGrants = newGrants })
                let nextSel = if newGrants.Length = 0 then 0 else clampInt 0 (newGrants.Length - 1) gi
                { m with Compartments = comps; SelectedGrantIdx = nextSel; StatusText = "Revoked " + targetGrant.Path; StatusOk = true },
                [ RevokeVfs(comp.Id, targetGrant.Id) ]

    | HitFlatpakRow fi ->
        if fi >= 0 && fi < m.Flatpaks.Length then
            { m with SelectedFlatpakIdx = fi; StatusText = m.Flatpaks.[fi].Name; StatusOk = true }, []
        else m, []

    | HitFlatpakLaunch ->
        match selectedFlatpak m with
        | None -> m, []
        | Some app ->
            { m with StatusText = "Launching " + app.Name; StatusOk = true },
            [ LaunchFlatpak(app.AppId, app.ProfileId) ]

    | HitFlatpakNewProfile ->
        match selectedFlatpak m with
        | None -> m, []
        | Some app ->
            let nextSeq = app.ProfileSeq + 1
            let newProf = defaultProfileId app.AppId nextSeq
            let fps = updateFlatpakAt m.Flatpaks m.SelectedFlatpakIdx (fun a -> { a with ProfileId = newProf; ProfileSeq = nextSeq })
            { m with Flatpaks = fps; StatusText = "New profile " + newProf; StatusOk = true },
            [ NewFlatpakProfile app.AppId ]

    | HitFlatpakResetProfile ->
        match selectedFlatpak m with
        | None -> m, []
        | Some app ->
            let fps = updateFlatpakAt m.Flatpaks m.SelectedFlatpakIdx (fun a -> { a with PortalGrants = 0 })
            { m with Flatpaks = fps; StatusText = "Reset " + app.ProfileId; StatusOk = true },
            [ ResetFlatpakProfile(app.AppId, app.ProfileId) ]

    | HitFlatpakPortalGrants ->
        let nextOpen = not m.PortalGrantsOpen
        { m with PortalGrantsOpen = nextOpen; StatusText = (if nextOpen then "Portal grants shown" else "Portal grants hidden"); StatusOk = true }, []

    | HitOpenContainers ->
        { m with StatusText = "Opening Containers/1"; StatusOk = true },
        [ OpenContainersApp ]

let update (m: Model) (ev: UiEvent) : Model * UiAction list =
    match ev with
    | Click(x, y) ->
        match hitTest m x y with
        | None -> { m with PressedTarget = None }, []
        | Some hb ->
            if not hb.Enabled then
                let guardMsg =
                    match hb.Target with
                    | HitDelete -> "Cannot delete System Linux"
                    | HitRollback -> "Rollback: persistent only"
                    | HitStartStop -> "System Linux is protected"
                    | _ -> m.StatusText
                { m with PressedTarget = None; StatusText = guardMsg; StatusOk = false }, []
            else
                let m1, acts = applyTarget { m with PressedTarget = Some hb.Target } hb.Target
                m1, acts

    | PointerMove(x, y) ->
        let hv =
            match hitTest m x y with
            | Some hb when hb.Enabled -> Some hb.Target
            | _ -> None
        if hv = m.HoverTarget then m, []
        else { m with HoverTarget = hv }, []

    | PointerUp ->
        if m.PressedTarget.IsNone then m, []
        else { m with PressedTarget = None }, []

    | SetTab t ->
        applyTarget m (HitTab t)

    | SelectCompartment id ->
        applyTarget m (HitCompartmentRow id)

    | SelectFlatpak idx ->
        applyTarget m (HitFlatpakRow idx)

    | SelectVfsGrant idx ->
        applyTarget m (HitVfsGrantRow idx)

    | ScrollCompartments delta ->
        let maxScroll = max 0 (m.Compartments.Length - 1)
        let ns = clampInt 0 maxScroll (m.CompScroll + delta)
        { m with CompScroll = ns }, []

    | Resize(w, h) ->
        { m with WinW = max 320 w; WinH = max 240 h }, []

    | Key(code, shift) ->
        if code = Key1 then applyTarget m (HitTab TabCompartments)
        elif code = Key2 then applyTarget m (HitTab TabFlatpaks)
        elif code = Key3 then applyTarget m (HitTab TabPodman)
        elif code = KeyEsc && m.PortalGrantsOpen then
            { m with PortalGrantsOpen = false; StatusText = "Portal grants hidden"; StatusOk = true }, []
        elif code = KeyTab && m.ActiveTab = TabCompartments then
            let step = if shift then focusSlotCount - 1 else 1
            let nf = (m.FocusIndex + step) % focusSlotCount
            { m with FocusIndex = nf }, []
        elif code = KeyUp then
            if m.ActiveTab = TabCompartments && m.Compartments.Length > 0 then
                let idx = max 0 (findCompartmentIndex m m.SelectedCompId)
                let ni = max 0 (idx - 1)
                let cid = m.Compartments.[ni].Id
                { m with SelectedCompId = cid; SelectedGrantIdx = 0; CompScroll = min m.CompScroll ni }, []
            elif m.ActiveTab = TabFlatpaks && m.Flatpaks.Length > 0 then
                let ni = max 0 (m.SelectedFlatpakIdx - 1)
                { m with SelectedFlatpakIdx = ni }, []
            else m, []
        elif code = KeyDown then
            if m.ActiveTab = TabCompartments && m.Compartments.Length > 0 then
                let idx = max 0 (findCompartmentIndex m m.SelectedCompId)
                let ni = min (m.Compartments.Length - 1) (idx + 1)
                let cid = m.Compartments.[ni].Id
                { m with SelectedCompId = cid; SelectedGrantIdx = 0 }, []
            elif m.ActiveTab = TabFlatpaks && m.Flatpaks.Length > 0 then
                let ni = min (m.Flatpaks.Length - 1) (m.SelectedFlatpakIdx + 1)
                { m with SelectedFlatpakIdx = ni }, []
            else m, []
        elif code = KeyEnter then
            if m.ActiveTab = TabCompartments then applyTarget m HitStartStop
            elif m.ActiveTab = TabFlatpaks then applyTarget m HitFlatpakLaunch
            else applyTarget m HitOpenContainers
        elif code = KeySpace && m.ActiveTab = TabCompartments then
            toggleFocusSlot m
        else m, []

// ============================================================================
// Pure LinuxRun/1 CapRpc Encoder (UiAction -> methodName, tab-delimited args)
// Zero BCL dependencies; shared by the kernel IPC adapter and FSI tests.
// ============================================================================

let private hexDigitLower (n: int) : char =
    if n < 10 then char (48 + n) else char (87 + n)

let private rgbToHex6 (hex: int) : string =
    let masked = hex &&& 0xFFFFFF
    let mutable out = "0x"
    let mutable sh = 20
    while sh >= 0 do
        out <- out + string (hexDigitLower ((masked >>> sh) &&& 0xF))
        sh <- sh - 4
    out

let private compWireId (c: Compartment) : string =
    if c.Mode = CoKernel then "cokernel" else c.Label

let private enabledToolchainsCsv (c: Compartment) : string =
    let mutable acc = ""
    for i = 0 to c.Toolchains.Length - 1 do
        if c.Toolchains.[i].Enabled then
            acc <- if acc.Length = 0 then c.Toolchains.[i].Id else acc + "," + c.Toolchains.[i].Id
    if acc.Length = 0 then "-" else acc

let private pendingEnabledToolchainsCsv (c: Compartment) : string =
    let mutable acc = ""
    for i = 0 to c.Toolchains.Length - 1 do
        if c.Toolchains.[i].Enabled && c.Toolchains.[i].Cache = FetchViaPodman then
            acc <- if acc.Length = 0 then c.Toolchains.[i].Id else acc + "," + c.Toolchains.[i].Id
    if acc.Length = 0 then "all" else acc

let private findCompartmentOpt (m: Model) (id: int) : Compartment option =
    let idx = findCompartmentIndex m id
    if idx >= 0 then Some m.Compartments.[idx] else None

let private findFlatpakByAppId (m: Model) (appId: string) : FlatpakApp option =
    let mutable found = None
    let mutable i = 0
    while found.IsNone && i < m.Flatpaks.Length do
        if m.Flatpaks.[i].AppId = appId then found <- Some m.Flatpaks.[i]
        i <- i + 1
    found

let private boolWire (v: bool) : string =
    if v then "true" else "false"

let private netPolicyWire (p: NetPolicy) : string =
    match p with
    | NetOff -> "off"
    | NetAllowlist -> "allowlist:localhost"
    | NetFull -> "full"

let isEmptyArgMethod (methodName: string) : bool =
    methodName = "list" || methodName = "list_toolchains" || methodName = "list_flatpaks"

let encodeLinuxRunAction (prevModel: Model) (nextModel: Model) (action: UiAction) : (string * string) option =
    match action with
    | CreatePersistent ->
        if nextModel.Compartments.Length = 0 then None
        else
            let nc = nextModel.Compartments.[nextModel.Compartments.Length - 1]
            let payload =
                nc.Label + "\t" + nc.Label + "\t" + nc.Label + "\t"
                + rgbToHex6 (colorHex nc.Color) + "\t" + boolWire nc.ShareNix + "\t"
                + enabledToolchainsCsv nc
            Some ("create_persistent", payload)
    | CreateEphemeral ->
        if nextModel.Compartments.Length = 0 then None
        else
            let nc = nextModel.Compartments.[nextModel.Compartments.Length - 1]
            let payload =
                nc.Label + "\t" + nc.Label + "\t" + nc.Label + "\t"
                + rgbToHex6 (colorHex nc.Color) + "\t" + boolWire nc.ShareNix + "\t"
                + enabledToolchainsCsv nc
            Some ("create_ephemeral", payload)
    | StartCompartment id ->
        match findCompartmentOpt nextModel id with
        | Some c -> Some ("start", compWireId c)
        | None -> None
    | StopCompartment id ->
        match findCompartmentOpt nextModel id with
        | Some c -> Some ("stop", compWireId c)
        | None -> None
    | RollbackCompartment id ->
        match findCompartmentOpt nextModel id with
        | Some c -> Some ("rollback", compWireId c)
        | None -> None
    | DeleteCompartment id ->
        match findCompartmentOpt prevModel id with
        | Some c -> Some ("delete", compWireId c)
        | None -> None
    | SetMarkingColor (id, col) ->
        match findCompartmentOpt nextModel id with
        | Some c ->
            Some ("set_marking", compWireId c + "\t" + c.Label + "\t" + rgbToHex6 (colorHex col) + "\ttrue")
        | None -> None
    | ToggleShareNix (id, enabled) ->
        match findCompartmentOpt nextModel id with
        | Some c ->
            Some ("set_toolchains", compWireId c + "\t" + boolWire enabled + "\t" + enabledToolchainsCsv c)
        | None -> None
    | ToggleToolchain (id, _, _) ->
        match findCompartmentOpt nextModel id with
        | Some c ->
            Some ("set_toolchains", compWireId c + "\t" + boolWire c.ShareNix + "\t" + enabledToolchainsCsv c)
        | None -> None
    | SyncNixClosures id ->
        match findCompartmentOpt prevModel id with
        | Some c -> Some ("sync_nix_closures", pendingEnabledToolchainsCsv c)
        | None -> Some ("sync_nix_closures", "all")
    | SetNetPolicy (id, pol) ->
        match findCompartmentOpt nextModel id with
        | Some c -> Some ("set_net", compWireId c + "\t" + netPolicyWire pol)
        | None -> None
    | GrantVfs (id, path, rw) ->
        match findCompartmentOpt nextModel id with
        | Some c when c.VfsGrants.Length > 0 ->
            let g = c.VfsGrants.[c.VfsGrants.Length - 1]
            let mode = if rw then "rw" else "ro"
            Some ("grant_vfs", compWireId c + "\tg" + string g.Id + "\t" + path + "\t" + mode)
        | _ -> None
    | RevokeVfs (id, grantId) ->
        match findCompartmentOpt prevModel id with
        | Some c -> Some ("revoke_vfs", compWireId c + "\tg" + string grantId)
        | None -> None
    | LaunchFlatpak (appId, profileId) ->
        Some ("launch_flatpak", appId + "\t" + profileId)
    | NewFlatpakProfile appId ->
        match findFlatpakByAppId nextModel appId with
        | Some app -> Some ("new_flatpak_profile", appId + "\t" + app.ProfileId + "\t" + app.ProfileId)
        | None -> None
    | ResetFlatpakProfile (appId, profileId) ->
        Some ("reset_flatpak_profile", appId + "\t" + profileId)
    | OpenContainersApp ->
        Some ("list_flatpaks", "")
    | ToggleAudio _
    | ToggleClipboard _ ->
        None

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
    { DispatchAction: UiAction -> unit
      RpcClient: CapRpc.Channel option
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
            out <- out @ [ Cmd.Clear(toColor hex) ]
        | RenderCmd.FillRect(r, hex) ->
            if r.W > 0 && r.H > 0 then
                out <- out @ [ rectCmd r hex ]
        | RenderCmd.BevelFrame(r, fill, tl, br, outer) ->
            if r.W >= 4 && r.H >= 4 then
                out <- out @
                    [ rectCmd r outer
                      rectCmd (mkRect (r.X + 1) (r.Y + 1) (r.W - 2) (r.H - 2)) fill
                      rectCmd (mkRect (r.X + 1) (r.Y + 1) (r.W - 2) 1) tl
                      rectCmd (mkRect (r.X + 1) (r.Y + 1) 1 (r.H - 2)) tl
                      rectCmd (mkRect (r.X + 1) (r.Y + r.H - 2) (r.W - 2) 1) br
                      rectCmd (mkRect (r.X + r.W - 2) (r.Y + 1) 1 (r.H - 2)) br ]
        | RenderCmd.SunkenPane(r, fill) ->
            if r.W >= 6 && r.H >= 6 then
                out <- out @
                    [ rectCmd (mkRect r.X r.Y r.W 1) ColPaneShadow
                      rectCmd (mkRect r.X r.Y 1 r.H) ColPaneShadow
                      rectCmd (mkRect r.X (r.Y + r.H - 1) r.W 1) ColWhite
                      rectCmd (mkRect (r.X + r.W - 1) r.Y 1 r.H) ColWhite
                      rectCmd (mkRect (r.X + 1) (r.Y + 1) (r.W - 2) (r.H - 2)) ColInnerBorder
                      rectCmd (mkRect (r.X + 2) (r.Y + 2) (r.W - 4) (r.H - 4)) fill ]
        | RenderCmd.SunkenCell(r, fill) ->
            if r.W >= 4 && r.H >= 4 then
                out <- out @
                    [ rectCmd (mkRect r.X r.Y r.W 1) ColCellShadow
                      rectCmd (mkRect r.X r.Y 1 r.H) ColCellShadow
                      rectCmd (mkRect r.X (r.Y + r.H - 1) r.W 1) ColWhite
                      rectCmd (mkRect (r.X + r.W - 1) r.Y 1 r.H) ColWhite
                      rectCmd (mkRect (r.X + 1) (r.Y + 1) (r.W - 2) (r.H - 2)) fill ]
        | RenderCmd.EtchedHLine(x, y, w) ->
            if w > 0 then
                out <- out @
                    [ rectCmd (mkRect x y w 1) ColCellShadow
                      rectCmd (mkRect x (y + 1) w 1) ColWhite ]
        | RenderCmd.Swatch(r, hex, selected) ->
            if r.W >= 4 && r.H >= 4 then
                let border = if selected then ColBtnOuterDefault else ColBtnOuter
                out <- out @
                    [ rectCmd r border
                      rectCmd (mkRect (r.X + 1) (r.Y + 1) (r.W - 2) (r.H - 2)) (if selected then ColWhite else hex)
                      rectCmd (mkRect (r.X + 2) (r.Y + 2) (r.W - 4) (r.H - 4)) hex ]
        | RenderCmd.Dot(cx, cy, rad, hex) ->
            let d = max 2 (rad * 2)
            out <- out @ [ rectCmd (mkRect (cx - rad) (cy - rad) d d) hex ]
        | RenderCmd.Text(x, y, size, bold, hex, txt) ->
            if txt.Length > 0 then
                let fonts = if bold then boldFonts else regFonts
                let runs = Text.layoutWithFallback fonts (float size) txt
                out <- out @ [ Cmd.DrawGlyphs(vec2 (float x) (float y), runs, Solid(toColor hex)) ]
    out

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
                match Fonts.defaultFace view with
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
                                    match Fonts.matchQuery view regInfo.Family 700 false with
                                    | Some bi ->
                                        match Fonts.readFace view bi.Handle with
                                        | Some bb ->
                                            let bh = WebFont.register registry bb
                                            if bh >= 3 then WebFont.scalableFace registry bh |> Option.defaultValue regFace
                                            else regFace
                                        | None -> regFace
                                    | None -> regFace
                                [ regFace; boldFace ], [ boldFace; regFace ]
        bufFrozenRelease fontsBuf
        result

let private invokeLinuxRun (rpcOpt: CapRpc.Value option) (prevModel: Model) (nextModel: Model) (action: UiAction) : string * bool =
    match rpcOpt with
    | None -> nextModel.StatusText, nextModel.StatusOk
    | Some rpc ->
        match encodeLinuxRunAction prevModel nextModel action with
        | None -> nextModel.StatusText, nextModel.StatusOk
        | Some (methodName, payload) ->
            let argVal =
                if isEmptyArgMethod methodName then CapRpc.Empty
                else CapRpc.Text payload
            match CapRpc.byName rpc methodName argVal with
            | CapRpc.Text _ ->
                putS "[LINUX-MGR] LinuxRun/1 "; putS methodName; putS " OK\n"
                nextModel.StatusText, true
            | CapRpc.Error code ->
                putS "[LINUX-MGR] LinuxRun/1 "; putS methodName; putS " ERR="; putd code; nl ()
                methodName + " err=" + string code, false
            | _ ->
                putS "[LINUX-MGR] LinuxRun/1 "; putS methodName; putS " unexpected reply\n"
                methodName + " failed", false

let private splitCharPure (s: string) (sep: char) : string[] =
    let parts = ResizeArray<string>()
    let mutable start = 0
    for i = 0 to s.Length - 1 do
        if s.[i] = sep then
            parts.Add(s.Substring(start, i - start))
            start <- i + 1
    parts.Add(s.Substring(start, s.Length - start))
    parts.ToArray()

let private parseHexColorPure (hexRgb: string) : MarkingColor =
    match hexRgb with
    | "7B4EA3" | "7b4ea3" | "805AD5" | "805ad5" -> Purple
    | "2E8B57" | "2e8b57" -> Green
    | "2B6CB0" | "2b6cb0" -> Blue
    | "C89D1A" | "c89d1a" -> Amber
    | "C0392B" | "c0392b" -> Red
    | "D35400" | "d35400" -> Orange
    | _ -> Purple

let private mergeLiveCompartments (model: Model) (raw: string) : Model =
    let items = ResizeArray<Compartment>()
    let mutable nextId = model.NextCompId
    for i = 0 to model.Compartments.Length - 1 do
        let c = model.Compartments.[i]
        items.Add c
        if c.Id >= nextId then nextId <- c.Id + 1
    let mutable added = false
    let mutable lastAddedId = model.SelectedCompId
    let lines = splitCharPure raw '\n'
    for li = 0 to lines.Length - 1 do
        let line = lines.[li]
        if line.Length > 0 then
            let cols = splitCharPure line '\t'
            if cols.Length >= 6 then
                let id = cols.[0]
                let name = cols.[1]
                let modeStr = cols.[2]
                let stateStr = cols.[3]
                let hexRgb = cols.[5]
                let mutable exists = false
                for ei = 0 to items.Count - 1 do
                    if items.[ei].Label = name || items.[ei].Label = id then
                        exists <- true
                if not exists then
                    let compId = nextId
                    nextId <- nextId + 1
                    items.Add
                        { Id = compId
                          Label = name
                          Mode = if modeStr = "persistent" then Persistent else Ephemeral
                          Running = (stateStr = "running")
                          Color = parseHexColorPure hexRgb
                          ForceSsd = true
                          ShareNix = true
                          Toolchains = defaultToolchains true false
                          Net = NetAllowlist
                          Audio = false
                          Clipboard = false
                          VfsGrants = [||] }
                    added <- true
                    lastAddedId <- compId
    if added then
        { model with
            Compartments = items.ToArray()
            NextCompId = nextId
            SelectedCompId = lastAddedId }
    else
        model

let private run (gpuPort: GpuPort, winW: int, winH: int, dispatch: UiAction -> unit, rpcChannelOpt: CapRpc.Channel option, fontsBuf: FrozenBuf) =
    bufCapStrict ()
    let safeW = max 320 winW
    let safeH = max 240 winH
    let (regFonts, boldFonts) = loadUiFonts fontsBuf
    let rpcOpt = Option.map CapRpc.root rpcChannelOpt
    match RawSurface.openClient gpuPort safeW safeH with
    | None ->
        putS "[LINUX-MGR] FAIL window open\n"
        Option.iter (fun rpc -> CapRpc.release rpc |> ignore) rpcOpt
    | Some surface ->
        let raster = Raster.create ()
        let mutable model = initialModel safeW safeH
        match rpcOpt with
        | Some rpc ->
            match CapRpc.byName rpc "list" CapRpc.Empty with
            | CapRpc.Text raw ->
                putS "[LINUX-MGR] LinuxRun/1 connected\n"
                model <- { mergeLiveCompartments model raw with StatusText = "LinuxRun/1 ready"; StatusOk = true }
            | CapRpc.Error code ->
                putS "[LINUX-MGR] WARN LinuxRun/1 list err="; putd code; nl ()
                model <- { model with StatusText = "LinuxRun/1 err=" + string code; StatusOk = false }
            | _ -> ()
        | None -> ()
        let mutable dirty = true
        let mutable pointerX = 0
        let mutable pointerY = 0
        let mutable running = true

        let present () =
            let cmds = renderCommands model |> toRendererCmds regFonts boldFonts
            raster.Init safeW safeH
            raster.Submit cmds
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
            dirty <- false

        present ()
        putS "[LINUX-MGR] ready\n"

        while running do
            let ev = RawSurface.poll surface
            let prevModel = model
            let mutable actions : UiAction list = []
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
            | BtnLeftUp | FocusOut ->
                let hadPressed = model.PressedTarget.IsSome
                let m1, a1 = update model PointerUp
                model <- m1
                actions <- a1
                if hadPressed then dirty <- true
            | s when (s >>> 16) = 0x0101 ->
                let code = s &&& 0xFFFF
                let m1, a1 = update model (Key(code, false))
                model <- m1
                actions <- a1
                dirty <- true
            | _ -> ()

            for a in actions do
                dispatch a
                let statusText, statusOk = invokeLinuxRun rpcOpt prevModel model a
                if statusText <> model.StatusText || statusOk <> model.StatusOk then
                    model <- { model with StatusText = statusText; StatusOk = statusOk }
                    dirty <- true

            if dirty then
                present ()

        RawSurface.retire surface
        Option.iter (fun rpc -> CapRpc.release rpc |> ignore) rpcOpt

let start (gpuPort: GpuPort) (winW: int) (winH: int) (env: Env) : ProcIdentity =
    let abort child =
        endpointAbort child
        if env.FontsBuf <> noFrozenBuf then bufFrozenReclaim env.FontsBuf child
    let id =
        spawnWithWiring "linux-manager" 0 (heapSize 16777216L<bytes>) 524288L<bytes>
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
                if not (gpuPortAvailable boundGpu) then None
                elif movedRpc.IsNone then None
                elif env.FontsBuf <> noFrozenBuf && not (bufFrozenShare env.FontsBuf child) then None
                else Some (boundGpu, winW, winH, env.DispatchAction, movedRpc.Value, env.FontsBuf))
            run abort
    if int64 id = 0L then
        gpuClosePort gpuPort
        match env.RpcClient with
        | Some ch ->
            if int64 ch.Send <> 0L then endpointCloseSend ch.Send |> ignore
            if int64 ch.Receive <> 0L then endpointCloseRecv ch.Receive |> ignore
        | None -> ()
        putS "[LINUX-MGR] FAIL spawn\n"
    id
#endif
