module Managed.Desktop

open Rbt.Renderer
open Composit.Shell
open ShellWire
module Panel = Composit.Shell.Apps.DesktopPanel
module SystemState = Composit.Applets.SystemState

// The host's control page and destination are borrowed for one dispatch.
// Nothing reachable from Desktop or the Wisp observers points into them.
type private Desktop =
    { Shell: Render.Desktop
      mutable Pixels: Framebuffer }

type private Session =
    { mutable Desktop: Desktop option
      mutable Now: int64
      mutable Stats: Services.Stats
      mutable Repaint: bool
      // The current operation is user input, so a theme change is the user's.
      mutable Activated: bool
      // The theme changed during this operation: refresh once it has finished.
      mutable Restyled: bool
      // Last theme seen, to ignore commits that change nothing.
      mutable Spec: string
      // UI typefaces offered before Start.
      Faces: GuestFaces.Receiver
      Commands: ResizeArray<int64> }

let private readStats page : Services.Stats =
    { CpuUsage = float (kRd32 page 16<bytes>) / 1000000.0
      Uptime = kRd64 page 24<bytes>
      MemUsed = kRd64 page 32<bytes>
      MemTotal = kRd64 page 40<bytes> }

let private readString page offset =
    let n = kRd32 page (offset * 1<bytes>)
    let value = strFromBytes (kAdd page ((offset + 4) * 1<bytes>)) (n * 1<bytes>)
    struct (value, nextString offset n)

let private enqueue session op arg = session.Commands.Add(pack op (int64 arg))

let private setCatalog session page =
    let count = kRd32 page (CatalogOffset * 1<bytes>)
    let names = Array.create count ""
    let mutable offset = CatalogOffset + 4
    for i = 0 to count - 1 do
        let struct (name, next) = readString page offset
        names.[i] <- name
        offset <- next
    Panel.setCatalog names (enqueue session Launch)

let private setAppearance page =
    let n = kRd32 page 0<bytes>
    if n <= 0 || n > MaxAppearanceBytes then 0L
    else
        let struct (spec, _) = readString page 0
        match Theme.parseAppearance spec with
        | None -> 0L
        | Some next ->
            if Theme.appearanceSpec next <> Theme.appearanceSpec (Theme.currentAppearance ()) then
                Theme.setAppearance next
            1L

let private readAppearance page =
    let spec = Theme.appearanceSpec (Theme.currentAppearance ())
    let n = strByteLen spec
    if int n > MaxAppearanceBytes then 0L
    else
        kWr32 page 0<bytes> (int n)
        strCopyBytes spec (kAdd page 4<bytes>) n |> ignore
        1L

/// The first source, before Start, decides whether the panel offers a choice at all.
let private setSource session (id: int64) =
    if not (validSource id) || (session.Desktop.IsSome && not (Panel.offersSources ())) then 0L
    else
        Panel.setInputSource (int id)
        1L

/// Theme.onChanged: runs for the host's changes and the settings popup's, often
/// inside a pointer handler. Only the latter are reported to the host.
let private appearanceChanged session =
    let current = Theme.currentAppearance ()
    let spec = Theme.appearanceSpec current
    if spec <> session.Spec then
        session.Spec <- spec
        // The host draws the wallpaper; this heap has no room for a copy. With
        // no backdrop selected, glass falls back to the public ink.
        PrismSurface.configure current.Wallpaper.Name current.Panel.Name
        session.Restyled <- true
        session.Repaint <- true
        if session.Activated then enqueue session AppearanceChanged 0

/// Panel height, popup origins and glass all follow the theme.
let private restyle (shell: Render.Desktop) =
    shell.PanelGlass <- None
    shell.LauncherGlass <- None
    shell.MeasuredWidth <- 0
    for window in shell.Windows do window.NeedsRedraw <- true
    Render.syncGeometry shell shell.Width shell.Height

let private updateWindows desktop page =
    let mutable offset = 8
    let mutable windows = []
    // The host writes the list back to front so each node is built only once.
    for _ = 1 to kRd32 page 4<bytes> do
        let id = kRd32 page (offset * 1<bytes>)
        let focused = kRd32 page ((offset + 4) * 1<bytes>) <> 0
        let struct (title, afterTitle) = readString page (offset + 8)
        let struct (appId, next) = readString page afterTitle
        let info: Apps.WindowInfo = { Id = id; Title = title; AppId = appId; Focused = focused }
        windows <- info :: windows
        offset <- next
    Render.updateWindows desktop.Shell (kRd32 page 0<bytes>) windows

// The moving heap bounds the desktop's area, independent of any larger physical
// scanout. Renderer uint32[] elements occupy a word each.
let private fits width height stride =
    width > 0 && height > 0 &&
    int64 width * int64 height <= int64 MaxViewportWidth * int64 MaxViewportHeight &&
    int64 stride >= int64 width * 4L && int64 height * int64 stride <= int64 MaxFrameBytes

let private blank width height = Framebuffer.ofArray (Array.zeroCreate<uint32> (width * height)) width height

let private start session page =
    let width = kRd32 page 0<bytes>
    let height = kRd32 page 4<bytes>
    if session.Desktop.IsSome || not (fits width height (width * 4)) then 0L
    else
        session.Now <- kRd64 page 8<bytes>
        session.Stats <- readStats page
        match GuestFaces.take session.Faces with
        | Some (regular, bold) -> Wisp.Layout.Font.install regular bold
        | None -> Wisp.Layout.Font.install (NotoSans.regular ()) (NotoSans.bold ())
        Services.install (fun () -> session.Now) (fun () -> session.Stats) "rbt-os"
        Panel.setLayout "full" "top-left"
        SystemState.Resolution.Value <- width, height
        SystemState.DisplayMode.Value <- "rbt-os"
        setCatalog session page
        Panel.setSession None None None None (Some (fun () -> enqueue session Exit 0)) None
        Panel.onFocusWindow <- enqueue session Focus
        Panel.onSwitchWorkspace <- enqueue session Switch
        Panel.onSelectSource <- fun id -> if session.Activated then enqueue session SelectSource id
        let shell = Render.createDesktop width height (fun () -> session.Repaint <- true)
        session.Desktop <- Some { Shell = shell; Pixels = blank width height }
        1L

let private blit desktop page =
    let target = kRd64 page 0<bytes>
    let stride = kRd32 page 8<bytes>
    let width = kRd32 page 12<bytes>
    let height = kRd32 page 16<bytes>
    if target = 0L || not (fits width height stride) then 0L
    else
        let resized = desktop.Pixels.W <> width || desktop.Pixels.H <> height
        if resized then
            Render.syncGeometry desktop.Shell width height
            SystemState.Resolution.Value <- width, height
            // Drop the old full-size backing before allocating the next one.
            desktop.Pixels <- blank 0 0
            desktop.Pixels <- blank width height
        let fb = desktop.Pixels
        if resized || kRd32 page 36<bytes> <> 0 then
            let ctx = DrawContext ()
            Render.drawDesktop desktop.Shell ctx
            Rbt.Stdlib.Array.fill fb.Px 0 fb.Px.Length 0u
            for command in ctx.ToCmds () do Raster.dispatch fb command
        Overlay.blit target stride (kRd32 page 20<bytes>) (kRd32 page 24<bytes>)
            (kRd32 page 28<bytes>) (kRd32 page 32<bytes>) 0 0 fb
        1L

let private result value = if value then 1L else 0L

let private dispatch session desktop op word =
    let shell = desktop.Shell
    let arg = int word
    let extra = int (word >>> 32) &&& 0xFFFFFF
    match op with
    | Catalog -> setCatalog session (kptrOf (payload word)); 1L
    | Windows -> updateWindows desktop (kptrOf (payload word)); 1L
    | Tick ->
        session.Now <- payload word
        Render.tick shell |> result
    | Stats -> session.Stats <- readStats (kptrOf (payload word)); 1L
    | Blit -> blit desktop (kptrOf (payload word))
    | Captures -> Render.captures shell arg extra |> result
    | ReservedTop -> int64 (Render.reservedTop shell)
    | Move -> Render.panelMove shell arg extra; 1L
    | Press | Release -> Render.panelButton shell arg extra (op = Press) |> result
    | Scroll -> Render.panelScroll shell (extra &&& 4095) (extra >>> 12) (float arg) |> result
    | Key -> (Render.overlayKey (uint32 arg) (extra <> 0) || Render.panelKey (uint32 arg) (extra <> 0)) |> result
    | Launcher -> Render.launcher shell; 1L
    | Help -> Render.toggleHelp shell; 1L
    | Dismiss ->
        Render.dismiss shell
        Panel.forgetSourceKeys ()
        1L
    | SetReducedMotion -> Panel.setReducedMotion (arg <> 0); 1L
    | IsAnimating -> Panel.isAnimating () |> result
    | ReadAppearance -> readAppearance (kptrOf (payload word))
    | ToggleAppearance -> Render.toggleAppearance shell; 1L
    | Dispose ->
        Render.disposeDesktop shell
        session.Desktop <- None
        Panel.setWallClock true
        Panel.setInputSource -1
        Panel.forgetSourceKeys ()
        1L
    | _ -> 0L

let create () =
    let session =
        { Desktop = None; Now = 0L; Repaint = false; Commands = ResizeArray<int64>(); Faces = GuestFaces.create ()
          Activated = false; Restyled = false; Spec = Theme.appearanceSpec (Theme.currentAppearance ())
          Stats = { CpuUsage = 0.0; Uptime = 0L; MemUsed = 0L; MemTotal = 0L } }
    Theme.onChanged <- fun _ -> appearanceChanged session
    let run (word: int64) =
        let op = int (word >>> 56)
        if op = Poll then
            if session.Commands.Count = 0 then 0L
            else
                let command = session.Commands.[0]
                session.Commands.RemoveAt 0
                command
        elif op = SupportsViewport then
            // A pure query: it leaves any pending notification for the next reply.
            result (session.Desktop.IsNone && validViewport (payload word))
        else
            session.Activated <- op = Press || op = Release || op = Scroll || op = Key
            let value =
                if op = Start then start session (kptrOf (payload word))
                elif op = SetAppearance then setAppearance (kptrOf (payload word))
                elif op = SetSource then setSource session (payload word)
                elif op = Face && session.Desktop.IsNone then
                    int64 (GuestFaces.receive session.Faces (kptrOf (payload word)))
                elif op = NoWallClock && session.Desktop.IsNone then
                    Panel.setWallClock false
                    1L
                else
                    match session.Desktop with
                    | Some desktop -> dispatch session desktop op word
                    | None -> 0L
            if session.Restyled then
                session.Restyled <- false
                match session.Desktop with
                | Some desktop -> restyle desktop.Shell
                | None -> ()
            let repaint = if session.Repaint then Repaint else 0L
            session.Repaint <- false
            value ||| repaint ||| (if session.Commands.Count <> 0 then Pending else 0L)
    run
