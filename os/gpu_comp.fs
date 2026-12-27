[<AutoOpen>]
module GpuComp

module Shell = ShellClient
module Server = Composit.Desktop.Server
module Window = Composit.Desktop.Window
module WM = CompositImage
module Scene = Composit.ScenePolicy
module Graph = Composit.Desktop.Scene

// ============================================================================
// Compositor (track J). A present shares one explicit buffer reference with
// the provider; the client still owns its own reference. The GPU proc composes every
// surface, back to front, over the desktop colour
// into the draw buffer and presents damaged regions (a flip on Intel). It
// keeps each surface's current buf until the next present replaces it or
// the surface is destroyed, so moves and overlaps recompose without the
// client; the replaced buf is released right after the compose that stops
// showing it. Only the provider proc owns the surface table and draws.
//
// Requests: [op][a][b][c][d] (i32), reply [rc]:
//   GPU_SURF_CREATE  x y w h       -> sid, or -1 (table full / bad size)
//   GPU_SURF_PRESENT sid buf stride -> 1, or 0 (bad sid / buf too small: the
//                                      reference is released anyway)
//   GPU_SURF_MOVE    sid x y        -> 1 / 0
//   GPU_SURF_DESTROY sid            -> 1 / 0
// ============================================================================
let GPU_SURF_CREATE  = 12
let GPU_SURF_PRESENT = 13
let GPU_SURF_MOVE    = 14
let GPU_SURF_DESTROY = 15
let GPU_SURF_PRESENT_ZC = 21
let private drawSolids = 20
let gpuSurfMax = 8
let gpuSurfBg = 0x1E2430
let private gpuSurfFlags = 12
let private gpuSurfSerial = 13
let private gpuSurfBufW = 14
let private gpuSurfBufH = 15
let private gpuSurfFull = 16
let private gpuSurfMaximized = 2
let private gpuSurfRestoreX = 17
let private gpuSurfRestoreY = 18
let private gpuSurfRestoreW = 19
let private gpuSurfRestoreH = 20
let private gpuSurfConfigPending = 21
let private gpuSurfDamageX = 22
let private gpuSurfDamageY = 23
let private gpuSurfDamageW = 24
let private gpuSurfDamageH = 25
let private gpuSurfWindow = 26
let private gpuSurfFenceDeadline = 27
let private gpuSurfFocusPending = 28
let private gpuSurfClosePending = 29
let private gpuSurfAwaitFrame = 30
let private gpuSurfGeneration = 31
let private frameInsets () =
    let theme = Composit.Shell.Theme.currentUiTheme ()
    let left, top = Composit.WindowDecorations.clientOffsetForTheme theme
    struct (left, top, theme.BorderWidth)
let private gpuDesktopMaxW = 3840
let private gpuDesktopMaxH = 2160
let private gpuDesktopStartX = 96
let private gpuDesktopStartY = 96
let private gpuDesktopWideStartW = 800
let private gpuDesktopWideOffset = 1040 - 544
type private SceneNode = Surface of int | PanelLayer | PointerLayer
let private gpuWindowMin = 24
// GT fence test for fenced presents: J3's gpuFenceDone (gpu_bo.fs, a
// lock-free read of the timeline breadcrumb).  GT work itself goes by
// message to gtReqRing.
let gpuFenceSignaled (f: int) = gpuFenceDone f
// Graphics lanes are provisioned by the composer, not opened by handle
// lookup. The client gets one transmit ticket and only its own receive
// tickets, never the controller or the provider side of any lane.
[<Struct>]
type GpuPort = private { Send: SendEndpoint; Reply: RecvEndpoint; Events: RecvEndpoint }

let gpuNoPort : GpuPort = { Send = 0L<sendendpoint>; Reply = 0L<recvendpoint>; Events = 0L<recvendpoint> }
let gpuPortAvailable (port: GpuPort) = int64 port.Send <> 0L && int64 port.Reply <> 0L

let gpuClosePort (port: GpuPort) =
    if int64 port.Send <> 0L then endpointCloseSend port.Send |> ignore
    if int64 port.Reply <> 0L then endpointCloseRecv port.Reply |> ignore
    if int64 port.Events <> 0L then endpointCloseRecv port.Events |> ignore

let private gpuTransferPort (port: GpuPort) (identity: ProcIdentity) keepTransfer =
    if not (gpuPortAvailable port) then gpuNoPort
    else
        let moved =
            { Send = endpointMoveSend port.Send identity keepTransfer
              Reply = endpointMoveRecv port.Reply identity keepTransfer
              Events = if int64 port.Events = 0L then port.Events else endpointMoveRecv port.Events identity keepTransfer }
        if gpuPortAvailable moved && (int64 port.Events = 0L || int64 moved.Events <> 0L) then moved
        else
            gpuClosePort port
            gpuNoPort

// A composer may delegate onward; the actual client gets no transfer right.
let gpuMovePort port identity = gpuTransferPort port identity true
let gpuBindPort port identity = gpuTransferPort port identity false

let gpuBindFramebufferPort (port: GpuPort) identity =
    if int64 port.Events <> 0L then endpointCloseRecv port.Events |> ignore
    gpuBindPort { Send = port.Send; Reply = port.Reply; Events = 0L<recvendpoint> } identity

[<Struct>]
type GpuServerPort = private {
    Request: RecvEndpoint
    Response: SendEndpoint
    Output: SendEndpoint
    Brightness: bool
    Render: bool
    Demo: bool
    AppTitle: string
    X: int
    Y: int
}

let private gpuNoServerPort =
    { Request = 0L<recvendpoint>; Response = 0L<sendendpoint>; Output = 0L<sendendpoint>
      Brightness = false; Render = false; Demo = false; AppTitle = ""; X = 0; Y = 0 }

let gpuWirePort (events: bool) (brightness: bool) (demo: bool) title x y enabled =
    if not enabled then struct (gpuNoPort, gpuNoServerPort)
    else
        // A 64-byte record also needs a length word and an empty ring slot.
        let struct (reqCtl, req, serverReq) = endpointCreate 32
        let struct (respCtl, serverResp, resp) = endpointCreate 16
        let struct (evCtl, serverEv, ev) =
            if events then endpointCreate 512 else struct (0L<endpointctl>, 0L<sendendpoint>, 0L<recvendpoint>)
        if int64 req = 0L || int64 resp = 0L || (events && int64 ev = 0L) then
            if int64 reqCtl <> 0L then endpointRevoke reqCtl |> ignore
            if int64 respCtl <> 0L then endpointRevoke respCtl |> ignore
            if int64 evCtl <> 0L then endpointRevoke evCtl |> ignore
            struct (gpuNoPort, gpuNoServerPort)
        else
            struct ({ Send = req; Reply = resp; Events = ev },
                    { Request = serverReq; Response = serverResp; Output = serverEv
                      Brightness = brightness; Render = false; Demo = demo; AppTitle = title; X = x; Y = y })

let gpuWireRenderPort () =
    let struct (client, server) = gpuWirePort false false false "" 0 0 true
    struct (client, { Request = server.Request; Response = server.Response; Output = server.Output
                      Brightness = false; Render = true; Demo = false; AppTitle = ""; X = 0; Y = 0 })

let private gpuTransferServerPort (port: GpuServerPort) identity keepTransfer =
    if int64 port.Request = 0L then port
    else
        { Request = endpointMoveRecv port.Request identity keepTransfer
          Response = endpointMoveSend port.Response identity keepTransfer
          Output = if int64 port.Output = 0L then port.Output else endpointMoveSend port.Output identity keepTransfer
          Brightness = port.Brightness; Render = port.Render; Demo = port.Demo; AppTitle = port.AppTitle; X = port.X; Y = port.Y }

let gpuMoveServerPort (port: GpuServerPort) identity = gpuTransferServerPort port identity false
let gpuDelegateServerPort (port: GpuServerPort) identity = gpuTransferServerPort port identity true

let gpuPortTokens (port: GpuPort) : struct (int64 * int64 * int64) =
    struct (int64 port.Send, int64 port.Reply, int64 port.Events)

let gpuPortFromTokens (sendTok: int64) (replyTok: int64) (evTok: int64) : GpuPort =
    { Send = sendTok * 1L<sendendpoint>; Reply = replyTok * 1L<recvendpoint>; Events = evTok * 1L<recvendpoint> }

type HostedOverlayAction =
    | OverlayNone
    | OverlayFocusWindow of int
    | OverlayFocusOrOpen of title: string * onExisting: (unit -> unit) * onOpen: (unit -> GpuServerPort option)

type HostedOverlay =
    { TopInset: int
      PopupBounds: unit -> struct (int * int)
      Blit: int64 -> int -> int -> int -> int -> int -> unit
      Captures: int -> int -> bool
      Move: int -> int -> bool
      Button: int -> int -> bool -> HostedOverlayAction
      Dismiss: unit -> bool
      Resize: int -> int -> unit
      UpdateWindows: (int * string * bool)[] -> unit
      Tick: bool -> bool
      OnBoot: unit -> GpuServerPort option[]
      Wakes: (Event * (int -> GpuServerPort option))[] }

let gpuServerPortMoved (old: GpuServerPort) (port: GpuServerPort) =
    int64 old.Request = 0L ||
    (int64 port.Request <> 0L && int64 port.Response <> 0L &&
     (int64 old.Output = 0L || int64 port.Output <> 0L))

let private gpuCloseServerPort (port: GpuServerPort) =
    if int64 port.Request <> 0L then endpointCloseRecv port.Request |> ignore
    if int64 port.Response <> 0L then endpointCloseSend port.Response |> ignore
    if int64 port.Output <> 0L then endpointCloseSend port.Output |> ignore

let gpuCloseServerPorts (ports: GpuServerPort[]) =
    for port in ports do gpuCloseServerPort port

let gpuEmptyServerPort : GpuServerPort = gpuNoServerPort
let gpuServerReq (port: GpuServerPort) = port.Request
let gpuServerResp (port: GpuServerPort) = port.Response
let gpuServerOutput (port: GpuServerPort) = port.Output

type private GpuServerClient = { Port: GpuServerPort; mutable Sender: int; mutable Retired: bool }

type private GpuInputSource =
    { Rx: RecvEndpoint
      mutable Dx: int
      mutable Dy: int
      mutable AbsX: int
      mutable AbsY: int
      mutable Mods: int
      mutable EatKey: int }

type DesktopShell =
    { Server: CompositImage.Instance
      Current: unit -> string[]
      Reopen: unit -> bool
      Clock: int64
      PoolPages: int
      Launch: int -> GpuServerPort option
      mutable Pending: int }

type private ParentSurface =
    { Pixels: KPtr
      Events: RecvEndpoint
      Sid: int
      mutable Serial: int
      mutable Dirty: KPtr
      mutable Rejections: int
      mutable Open: bool
      mutable Focused: bool
      Reply: RecvEndpoint
      mutable InFlight: bool
      mutable SentAt: int64<us>
      mutable Blocked: Event
      Present: int -> KPtr -> Event option }

// The surface page holds eight 256-byte slots and a 64-byte request.
// Its tail stores outgoing damage and each spare's outstanding repair;
// a physical compositor uses the outgoing slot for the console instead.
let private gpuDamageStorage surfaces = kAdd surfaces 2112<bytes>
let private parentMarkDirty (p: ParentSurface) x0 y0 x1 y1 =
    gpuRegionAdd p.Dirty x0 y0 x1 y1

type private GpuSurfaceState = {
    Surfaces: KPtr
    Titles: string[]
    Clients: GpuServerClient[]
    RenderSeam: RenderTable
    Renderer: GtSurfacePort option
    Parent: ParentSurface option
    mutable Width: int
    mutable Height: int
    ApplicationDesktop: bool
    Shell: DesktopShell option
    mutable DesktopWideFirst: bool
    mutable FrameMargin: int
    mutable PopupRight: int
    mutable PopupBottom: int
    mutable MaxInputUs: int64
    mutable MaxWorkUs: int64
    mutable MaxPresentUs: int64
    mutable NextReport: Deadline
    Frame: Server.Frame
    Cursor: Rbt.Renderer.Types.Framebuffer
    mutable Graph: Graph.Graph<int, SceneNode> option
    Desktop: CompositImage.Instance
    FocusFollowsMouse: bool
    UiFonts: DesktopHost.UiFonts option
    mutable Chrome: DesktopHost.Chrome option
    mutable Layer: Shell.Layer option
    Overlay: HostedOverlay option
    mutable PendingAttach: GpuServerPort option
    mutable Hidden: int
    mutable ControlMask: int
    mutable FenceMask: int
    mutable FenceEpoch: int64
    mutable WindowsChanged: bool
    mutable PointerX: int
    mutable PointerY: int
    mutable PointerOn: bool
    mutable PointerHidden: bool
    mutable NextSerial: int
    mutable Composes: int
    mutable Released: int
    mutable Buttons: int
    mutable GrabSid: int
    mutable DragSid: int
    mutable DragEdges: uint32
    mutable DragLeft: int
    mutable DragTop: int
    mutable DragWidth: int
    mutable DragHeight: int
    mutable DragX: int
    mutable DragY: int
    mutable ConsoleMods: int
    mutable Connected: int
    mutable Reaped: int
    mutable ReapWaiter: int
    mutable ConStore: KPtr
    mutable ConSid: int
    ConsoleOutput: SendEndpoint
}

let private gpuSurfaceState surfaces clients console renderer applicationDesktop (parent: ParentSurface option) width height shell uiFonts =
    match parent with
    | Some p ->
        p.Dirty <- gpuDamageStorage surfaces
        for i = 1 to 2 do
            gpuRegionAdd (kAdd p.Dirty (i * gpuRegionBytes)) 0 0 width height
    | None -> ()
    { Surfaces = surfaces
      Titles = Array.create gpuSurfMax ""
      Clients = clients
      RenderSeam = renderTableCreate clients.Length
      Renderer = renderer
      Parent = parent
      Width = width
      Height = height
      ApplicationDesktop = applicationDesktop
      Shell = shell
      DesktopWideFirst = false
      FrameMargin = 1
      PopupRight = 0
      PopupBottom = 0
      MaxInputUs = 0L
      MaxWorkUs = 0L
      MaxPresentUs = 0L
      NextReport = deadlineInMs 1000L<ms>
      Frame = Server.createFrame ()
      Cursor = Graph.cursor ()
      Graph = None
      Desktop = (match shell with Some app -> app.Server | None -> WM.builtin gpuSurfMax)
      FocusFollowsMouse = (Composit.Shell.Theme.currentUiTheme ()).TabStyle = Composit.Shell.Theme.Wm2
      UiFonts = uiFonts
      Chrome = None
      Layer = None
      Overlay = None
      PendingAttach = None
      Hidden = 0
      ControlMask = 0
      FenceMask = 0
      FenceEpoch = 0L
      WindowsChanged = true
      PointerX = 0
      PointerY = 0
      PointerOn = false
      PointerHidden = false
      NextSerial = 0
      Composes = 0
      Released = 0
      Buttons = 0
      GrabSid = -1
      DragSid = -1
      DragEdges = 0u
      DragLeft = 0
      DragTop = 0
      DragWidth = 0
      DragHeight = 0
      DragX = 0
      DragY = 0
      ConsoleMods = 0
      Connected = 0
      Reaped = 0
      ReapWaiter = 0
      ConStore = kptrNull
      ConSid = -1
      ConsoleOutput = console }


// Surface fields are 64-bit slots; int fields go through gpuSurfGet/Set,
// field 8 (raw pixels, the console store) through gpuSurfGetK/SetK.
let private gpuSurfOff sid f = (sid * 256 + f * 8) * 1<bytes>
let private gpuSurfGet (state: GpuSurfaceState) (sid: int) (f: int) = int (kRd64 state.Surfaces (gpuSurfOff sid f))
let private gpuSurfSet (state: GpuSurfaceState) (sid: int) (f: int) (v: int) = kWr64 state.Surfaces (gpuSurfOff sid f) (int64 v)
let private gpuSurfGetK (state: GpuSurfaceState) (sid: int) (f: int) : KPtr = kRdPtr state.Surfaces (gpuSurfOff sid f)
let private gpuSurfSetK (state: GpuSurfaceState) (sid: int) (f: int) (k: KPtr) = kWrPtr state.Surfaces (gpuSurfOff sid f) k

let private gpuDecorated (state: GpuSurfaceState) s =
    gpuSurfGet state s gpuSurfFull <> 1 && (gpuSurfGet state s gpuSurfFlags &&& COMP_F_DECORATED) <> 0

let private gpuWindowResizable (state: GpuSurfaceState) s =
    gpuSurfGet state s gpuSurfFull = 0 &&
    (state.ApplicationDesktop || (gpuSurfGet state s gpuSurfFlags &&& COMP_F_RESIZABLE) <> 0)

let private gpuDesktopNegotiatesSize (state: GpuSurfaceState) flags =
    let required = COMP_F_DECORATED ||| COMP_F_RESIZABLE
    state.ApplicationDesktop && (flags &&& required) = required

// Desktop chrome can resize every viewport. Only an opted-in decorated
// client reallocates its backing pixels; the other grants stay fixed.
let private gpuFixedProjection (state: GpuSurfaceState) s =
    state.ApplicationDesktop && gpuSurfGet state s gpuSurfWindow = 1 &&
    not (gpuDesktopNegotiatesSize state (gpuSurfGet state s gpuSurfFlags))

let private gpuBufferSize (state: GpuSurfaceState) s =
    if gpuFixedProjection state s then
        struct (gpuSurfGet state s gpuSurfBufW, gpuSurfGet state s gpuSurfBufH)
    else struct (gpuSurfGet state s 4, gpuSurfGet state s 5)

let private gpuSurfaceFill (state: GpuSurfaceState) x y w h color =
    match state.Parent with
    | None -> gpuFillRect x y w h color |> ignore
    | Some parent ->
        for row = y to y + h - 1 do
            gpuFillSpanK (kAdd parent.Pixels ((row * state.Width + x) * 4<bytes>)) w color
            if row &&& 63 = 63 then procCheckpoint () |> ignore

let private gpuFillClipped state bx0 by0 bx1 by1 x y w h color =
    let struct (x0, y0, width, height) = Composit.ScenePolicy.clip bx0 by0 bx1 by1 x y w h
    if width > 0 then gpuSurfaceFill state x0 y0 width height color

// Ink only, in the shadow framebuffer and clipped to the current damage.
// The caller has already filled (and marked dirty) the underlying rectangle.
let gpuDrawInk fb pitch bx0 by0 bx1 by1 x y endX (text: string) color =
    let x1 = gpuMin (gpuMin bx1 endX) (x + int (strByteLen text) * fontW)
    let x0 = gpuMax bx0 x
    let y0 = gpuMax by0 y
    let y1 = gpuMin by1 (y + fontH)
    if x1 > x0 && y1 > y0 then
        let mutable i = (x0 - x) / fontW
        while x + i * fontW < x1 do
            let left = x + i * fontW
            let glyph = (strByteAt text i &&& 0x7F) * fontH
            let first = gpuMax x0 left
            let last = gpuMin x1 (left + fontW)
            for py = y0 to y1 - 1 do
                let row = kAdd fb ((py * pitch) * 1<bytes>)
                let bits = fontGlyphs.[glyph + py - y]
                for px = first to last - 1 do
                    if (bits &&& (0x80 >>> (px - left))) <> 0 then
                        kWr32 row ((px * 4) * 1<bytes>) color
            i <- i + 1

let private gpuDesktopBackground state x0 y0 x1 y1 =
    let color =
        if state.Layer.IsNone && not state.ApplicationDesktop then gpuSurfBg
        else int (Rbt.Renderer.Types.Pixel.fromColor (Composit.Shell.Theme.currentUiTheme ()).DesktopColor) &&& 0xffffff
    gpuSurfaceFill state x0 y0 (x1 - x0) (y1 - y0) color

let private gpuTitle state s =
    let custom = state.Titles.[s]
    if custom <> "" then custom
    else
        let owner = gpuSurfGet state s 7
        if owner > 0 then state.Clients.[owner - 1].Port.AppTitle else ""

let private gpuMakeChrome state =
    match state.UiFonts with
    | Some fonts -> DesktopHost.chromeWithFonts gpuSurfMax fonts
    | None -> DesktopHost.chrome gpuSurfMax

let private gpuNode state s =
    let chrome =
        match state.Chrome with
        | Some current -> current
        | None ->
            let created = gpuMakeChrome state
            state.Chrome <- Some created
            created
    DesktopHost.node chrome s (gpuTitle state s) (WM.focused state.Desktop = s)
        (gpuSurfGet state s 2) (gpuSurfGet state s 3) (gpuSurfGet state s 4) (gpuSurfGet state s 5)

let private gpuLayerBlit (state: GpuSurfaceState) bx0 by0 bx1 by1 x y pixels =
    let struct (target, stride) =
        match state.Parent with
        | Some p -> struct (p.Pixels, state.Width * 4)
        | None -> struct (gpuFbK (), gpuFbStride)
    Overlay.blit (int64 target) stride bx0 by0 bx1 by1 x y pixels

let private gpuVisible state sid =
    state.Hidden &&& (1 <<< sid) = 0 && WM.isVisible state.Desktop sid

// Scatter buffers use the same clipped box without making a contiguous copy.
let private gpuBlitScatter (state: GpuSurfaceState) b stride x y ix0 iy0 ix1 iy1 =
    let struct (fb, pitch) =
        match state.Parent with
        | Some p -> struct (p.Pixels, state.Width * 4)
        | None -> struct (gpuFbK (), gpuFbStride)
    let mutable row = iy0
    while row < iy1 do
        let mutable col = ix0
        while col < ix1 do
            let off = (row - y) * stride + (col - x) * 4
            let n = gpuMin (ix1 - col) (bufSpan b off / 4)
            let src = bufAtK (bufH b) off (n * 4)
            let dst = kAdd fb ((row * pitch + col * 4) * 1<bytes>)
            gpuCopySpanK dst src n
            col <- col + n
        if state.Parent.IsNone then gpuYieldPoint ()
        elif row &&& 63 = 63 then procCheckpoint () |> ignore
        row <- row + 1
    if state.Parent.IsNone then gpuDirtyUnion ix0 iy0 ix1 iy1

let private gpuSurfBlitBox (state: GpuSurfaceState) s bx0 by0 bx1 by1 =
    let x = gpuSurfGet state s 2
    let y = gpuSurfGet state s 3
    let w = gpuSurfGet state s 4
    let h = gpuSurfGet state s 5
    let b = gpuSurfGet state s 1
    let raw = gpuSurfGetK state s 8
    let pw = if not (kIsNull raw) then w elif b <> 0 then gpuMin w (gpuSurfGet state s gpuSurfBufW) else 0
    let ph = if not (kIsNull raw) then h elif b <> 0 then gpuMin h (gpuSurfGet state s gpuSurfBufH) else 0
    if gpuSurfGet state s gpuSurfWindow = 1 then
        // Newly exposed parts stay opaque while the guest catches up to a resize.
        gpuFillClipped state bx0 by0 bx1 by1 (x + pw) y (w - pw) ph 0x11151D
        gpuFillClipped state bx0 by0 bx1 by1 x (y + ph) w (h - ph) 0x11151D
    let ix0 = gpuMax bx0 x
    let iy0 = gpuMax by0 y
    let ix1 = gpuMin bx1 (x + pw)
    let iy1 = gpuMin by1 (y + ph)
    if ix1 > ix0 && iy1 > iy0 then
        let stride = gpuSurfGet state s 6
        if b <> 0 && bufChunks b > 1 then gpuBlitScatter state b stride x y ix0 iy0 ix1 iy1
        else
            let pix = if b = 0 then raw else bufAddrK (bufH b)
            match state.Parent with
            | Some parent ->
                let src = kAdd pix (((iy0 - y) * stride + (ix0 - x) * 4) * 1<bytes>)
                let dst = kAdd parent.Pixels ((iy0 * state.Width + ix0) * 4<bytes>)
                kCopyRows dst (state.Width * 4<bytes>) src (stride * 1<bytes>) ((ix1 - ix0) * 4<bytes>) (iy1 - iy0)
            | None -> gpuBlitK pix (ix0 - x) (iy0 - y) ix0 iy0 (ix1 - ix0) (iy1 - iy0) stride |> ignore

    if gpuDecorated state s then
        let node = gpuNode state s
        state.FrameMargin <- max state.FrameMargin (Window.paintMargin node)
        Window.raster node (fun x y pixels ->
            gpuLayerBlit state bx0 by0 bx1 by1 x y pixels)

let private gpuScene state =
    match state.Graph with
    | Some graph -> graph
    | None ->
        let project sid = if gpuVisible state sid then Some sid else None
        let graph = Graph.build (WM.count state.Desktop) (WM.item state.Desktop) project Surface [] [PanelLayer; PointerLayer]
        state.Graph <- Some graph
        graph

let private gpuSurfOverlayBox (state: GpuSurfaceState) cx0 cy0 cx1 cy1 =
    Graph.render (gpuScene state) (fun node ->
            match node with
            | Surface sid -> gpuSurfBlitBox state sid cx0 cy0 cx1 cy1
            | PanelLayer ->
                match state.Layer, state.Parent with
                | Some layer, Some parent ->
                    Shell.blit layer state.Width state.Height parent.Pixels (state.Width * 4) cx0 cy0 cx1 cy1
                | None, Some parent ->
                    match state.Overlay with
                    | Some ov -> ov.Blit (int64 parent.Pixels) (state.Width * 4) cx0 cy0 cx1 cy1
                    | None -> ()
                | None, None ->
                    match state.Overlay with
                    | Some ov -> ov.Blit (int64 (gpuFbK ())) gpuFbStride cx0 cy0 cx1 cy1
                    | None -> ()
                | _ -> ()
            | PointerLayer ->
                if state.PointerOn && not state.PointerHidden then
                    gpuLayerBlit state cx0 cy0 cx1 cy1 state.PointerX state.PointerY state.Cursor)
    state.Composes <- state.Composes + 1

let private gpuBoxCoveredByOpaque state cx0 cy0 cx1 cy1 =
    let mutable covered = false
    let mutable i = 0
    while not covered && i < gpuSurfMax do
        if gpuSurfGet state i 0 = 1 && gpuVisible state i &&
           (gpuSurfGet state i gpuSurfFlags &&& COMP_F_OPAQUE) <> 0 then
            let b = gpuSurfGet state i 1
            let raw = gpuSurfGetK state i 8
            if b <> 0 || not (kIsNull raw) then
                let x = gpuSurfGet state i 2
                let y = gpuSurfGet state i 3
                let w = gpuSurfGet state i 4
                let h = gpuSurfGet state i 5
                let pw = if not (kIsNull raw) then w else gpuMin w (gpuSurfGet state i gpuSurfBufW)
                let ph = if not (kIsNull raw) then h else gpuMin h (gpuSurfGet state i gpuSurfBufH)
                if x <= cx0 && y <= cy0 && x + pw >= cx1 && y + ph >= cy1 then
                    covered <- true
        i <- i + 1
    covered

// Recompose a screen box: desktop colour (only where not covered by an opaque surface),
// then every surface back to front.
let private gpuSurfComposeBox (state: GpuSurfaceState) (x0: int) (y0: int) (x1: int) (y1: int) =
    let cx0 = gpuClamp x0 0 state.Width
    let cy0 = gpuClamp y0 0 state.Height
    let cx1 = gpuClamp x1 0 state.Width
    let cy1 = gpuClamp y1 0 state.Height
    if not state.Frame.Pending && cx1 > cx0 && cy1 > cy0 then
        if not (gpuBoxCoveredByOpaque state cx0 cy0 cx1 cy1) then
            gpuDesktopBackground state cx0 cy0 cx1 cy1
        gpuSurfOverlayBox state cx0 cy0 cx1 cy1
        match state.Parent with
        | Some p -> parentMarkDirty p cx0 cy0 cx1 cy1
        | None -> ()

let private gpuSurfComposeFrame (state: GpuSurfaceState) decorated x y w h =
    let struct (left, top, border) = if decorated then frameInsets () else struct (0, 0, 0)
    // Include the old active shadow even after focus or geometry changes.
    let rim = if decorated then state.FrameMargin else 0
    gpuSurfComposeBox state (x - left - rim) (y - top - rim) (x + w + border + rim) (y + h + border + rim)

let private gpuSurfComposeSlot (state: GpuSurfaceState) (s: int) =
    if gpuDecorated state s && gpuSurfGet state s 0 = 1 && gpuVisible state s then
        state.FrameMargin <- max state.FrameMargin (Window.paintMargin (gpuNode state s))
    gpuSurfComposeFrame state (gpuDecorated state s) (gpuSurfGet state s 2) (gpuSurfGet state s 3) (gpuSurfGet state s 4) (gpuSurfGet state s 5)

let mutable private displaySubmissions = 0L
let mutable private displayLastUs = 0L
let mutable private displayMaxUs = 0L
let displaySubmissionStats () = struct (displaySubmissions, displayLastUs, displayMaxUs)

let private gpuSurfFlushDirty (state: GpuSurfaceState) =
    if state.Frame.Pending then
        Server.beginFrame state.Frame
        gpuSurfComposeBox state 0 0 state.Width state.Height
    if state.Parent.IsSome then
        match state.Parent with
        | Some p when gpuRegionCount p.Dirty > 0 && p.Open && not p.InFlight &&
                      (p.Rejections = 0 || nowUs () >= p.SentAt + 16000L<us>) ->
            match p.Blocked with
            | Never ->
                p.SentAt <- nowUs ()
                match p.Present p.Serial p.Dirty with
                | None ->
                    p.InFlight <- true
                    gpuRegionClear p.Dirty
                | Some event -> p.Blocked <- event
            | _ -> ()
        | _ -> ()
    elif gpuDirtyAny = 1 then
        let start = nowUs ()
        if gpuComposeFlushDirty state.Renderer = 1 then
            let elapsed = int64 (nowUs () - start)
            displayLastUs <- elapsed
            displayMaxUs <- max displayMaxUs elapsed
            displaySubmissions <- displaySubmissions + 1L
    Server.finishFrame state.Frame

let private gpuSurfOk (state: GpuSurfaceState) (sid: int) = if sid >= 0 && sid < gpuSurfMax && gpuSurfGet state sid 0 = 1 then 1 else 0
// Owner 0 is the host log surface; client owners are assigned by the provider lane.
let private gpuSurfMine (state: GpuSurfaceState) (sid: int) (owner: int) = if gpuSurfOk state sid = 1 && gpuSurfGet state sid 7 = owner then 1 else 0

let private gpuSurfToken state sid =
    if sid < 0 then -1
    else ((gpuSurfGet state sid gpuSurfGeneration - 1) <<< 3) ||| sid

// A surface token is relative to the lane and generation, not authority
// to select a slot. Old events and commands cannot name a replacement.
let private gpuSurfResolve state owner token window =
    let sid = token &&& (gpuSurfMax - 1)
    if token >= 0 && gpuSurfMine state sid owner = 1 && gpuSurfToken state sid = token &&
       gpuSurfGet state sid gpuSurfWindow = window then sid
    else -1

let private gpuSurfRelease (state: GpuSurfaceState) (h: int) =
    if h <> 0 then
        bufRelease h
        state.Released <- state.Released + 1

let private gpuSurfCreate (state: GpuSurfaceState) (owner: int) (x: int) (y: int) (w: int) (h: int) =
    let mutable sid = -1
    let mutable s = 0
    while s < gpuSurfMax do
        if sid < 0 && gpuSurfGet state s 0 = 0 && gpuSurfGet state s gpuSurfGeneration < 0x10000000 then sid <- s
        s <- s + 1
    if sid >= 0 && w > 0 && h > 0 && w <= bufMaxBytes / 4 / h then
        let generation = gpuSurfGet state sid gpuSurfGeneration + 1
        kZero (kAdd state.Surfaces (gpuSurfOff sid 0)) 256<bytes>
        gpuSurfSet state sid gpuSurfGeneration generation
        gpuSurfSet state sid 0 1
        gpuSurfSet state sid 2 (gpuClamp x (-w) state.Width)
        gpuSurfSet state sid 3 (gpuClamp y (-h) state.Height)
        gpuSurfSet state sid 4 w
        gpuSurfSet state sid 5 h
        gpuSurfSet state sid 6 (w * 4)
        gpuSurfSet state sid 7 owner
        state.Titles.[sid] <- ""
        WM.map state.Desktop sid
        state.Graph <- None
        state.WindowsChanged <- true
        sid
    else -1

let private gpuSurfCancelPending (state: GpuSurfaceState) sid =
    state.FenceMask <- state.FenceMask &&& ~~~(1 <<< sid)
    let b = gpuSurfGet state sid 9
    gpuSurfSet state sid 9 0
    gpuSurfRelease state b

// Full damage is needed for the first frame at a new size, or after an
// intermediate asynchronous frame was skipped. Otherwise compose only damage.
let private gpuSurfShow (state: GpuSurfaceState) sid buf stride dx dy dw dh regions =
    let old = gpuSurfGet state sid 1
    let full = old = 0 || (dw = 0 && kIsNull regions) || gpuSurfGet state sid gpuSurfAwaitFrame = 1
    gpuSurfSet state sid gpuSurfAwaitFrame 0
    gpuSurfSet state sid 1 buf
    gpuSurfSet state sid 6 stride
    let w = gpuSurfGet state sid 4
    let h = gpuSurfGet state sid 5
    if not (gpuFixedProjection state sid) then
        gpuSurfSet state sid gpuSurfBufW w
        gpuSurfSet state sid gpuSurfBufH h
    if full then gpuSurfComposeSlot state sid
    elif not (kIsNull regions) then
        let x = gpuSurfGet state sid 2
        let y = gpuSurfGet state sid 3
        for i = 0 to gpuRegionCount regions - 1 do
            let struct (x0, y0, x1, y1) = gpuRegionBox regions i
            if x0 < w && y0 < h then
                gpuSurfComposeBox state (x + x0) (y + y0) (x + gpuMin w x1) (y + gpuMin h y1)
    elif dx < w && dy < h then
        let x = gpuSurfGet state sid 2 + dx
        let y = gpuSurfGet state sid 3 + dy
        gpuSurfComposeBox state x y (x + gpuMin dw (w - dx)) (y + gpuMin dh (h - dy))
    gpuSurfFlushDirty state
    gpuSurfRelease state old

let private gpuSurfSubmit (state: GpuSurfaceState) sid buf stride fence dx dy dw dh =
    let skipped = gpuSurfGet state sid 9 <> 0
    gpuSurfCancelPending state sid
    let dw = if skipped then 0 else dw
    if fence <> 0 && state.FenceMask = 0 then state.FenceEpoch <- gpuFenceEpoch ()
    if fence <> 0 && gpuFenceSignaled fence = 0 then
        state.FenceMask <- state.FenceMask ||| (1 <<< sid)
        gpuSurfSet state sid 9 buf
        gpuSurfSet state sid 10 fence
        gpuSurfSet state sid 11 stride
        gpuSurfSet state sid gpuSurfDamageX dx
        gpuSurfSet state sid gpuSurfDamageY dy
        gpuSurfSet state sid gpuSurfDamageW dw
        gpuSurfSet state sid gpuSurfDamageH dh
        kWrDeadline state.Surfaces (gpuSurfOff sid gpuSurfFenceDeadline) (deadlineInMs 250L<ms>)
    else gpuSurfShow state sid buf stride dx dy dw dh kptrNull

// Snapshot before reading any breadcrumb so concurrent publications remain
// observable when the compositor rearms its wait.
let private gpuSurfPromote (state: GpuSurfaceState) =
    state.FenceEpoch <- gpuFenceEpoch ()
    let mutable mask = state.FenceMask
    while mask <> 0 do
        let s = gpuFirstSlot mask
        mask <- mask &&& (mask - 1)
        if gpuFenceSignaled (gpuSurfGet state s 10) = 1 then
            let pend = gpuSurfGet state s 9
            state.FenceMask <- state.FenceMask &&& ~~~(1 <<< s)
            gpuSurfSet state s 9 0
            gpuSurfShow state s pend (gpuSurfGet state s 11) (gpuSurfGet state s gpuSurfDamageX) (gpuSurfGet state s gpuSurfDamageY)
                (gpuSurfGet state s gpuSurfDamageW) (gpuSurfGet state s gpuSurfDamageH) kptrNull
        elif deadlinePassed (kRdDeadline state.Surfaces (gpuSurfOff s gpuSurfFenceDeadline)) then
            gpuSurfCancelPending state s
            gpuSurfSet state s gpuSurfAwaitFrame 1

let private gpuSurfFits buf stride w h =
    buf <> 0 && stride >= w * 4 && (stride &&& 3) = 0 && stride <= bufCap buf / h

let private gpuSurfPresent (state: GpuSurfaceState) (owner: int) (sid: int) (buf: int) (stride0: int) (fence: int) =
    if gpuSurfMine state sid owner = 0 || (state.Parent.IsSome && fence <> 0) then
        gpuSurfRelease state buf
        0
    else
        let w = gpuSurfGet state sid 4
        let h = gpuSurfGet state sid 5
        let stride = if stride0 > 0 then stride0 else w * 4
        if not (gpuSurfFits buf stride w h) then
            gpuSurfRelease state buf
            0
        else
            gpuSurfSubmit state sid buf stride fence 0 0 0 0
            1

// Track 2: Zero-copy GPU texture/BO -> compositor presentation path.
// Attempts direct GPU resource scanout without CPU TRANSFER_FROM_HOST_3D
// readback when supported; falls back safely to BGRA32 buf present otherwise.
// Returns struct (status, usedZeroCopy, usedFallback).
let private gpuSurfPresentZeroCopy (state: GpuSurfaceState) (owner: int) (sid: int) (texHandle: int) (fallbackBuf: int) (stride0: int) (fmt: int) (fence: int) =
    if gpuSurfMine state sid owner = 0 || state.Parent.IsSome then
        if fallbackBuf <> 0 then gpuSurfRelease state fallbackBuf
        struct (0, false, false)
    else
        let w = gpuSurfGet state sid 4
        let h = gpuSurfGet state sid 5
        let stride = if stride0 > 0 then stride0 else w * 4
        let client = owner - 1
        if texHandle >= 0 && vgpuIsVirglReady () &&
           vgpuPresentResourceZeroCopy state.RenderSeam client texHandle w h stride fmt = RENDER_OK then
            if fallbackBuf <> 0 then gpuSurfRelease state fallbackBuf
            struct (1, true, false)
        elif fallbackBuf <> 0 && gpuSurfPresent state owner sid fallbackBuf stride fence = 1 then
            struct (1, false, true)
        else
            if fallbackBuf <> 0 then gpuSurfRelease state fallbackBuf
            struct (0, false, false)

let private gpuSurfMove (state: GpuSurfaceState) (owner: int) (sid: int) (nx: int) (ny: int) =
    if gpuSurfMine state sid owner = 0 then 0
    else
    let ox = gpuSurfGet state sid 2
    let oy = gpuSurfGet state sid 3
    let w = gpuSurfGet state sid 4
    let h = gpuSurfGet state sid 5
    gpuSurfSet state sid 2 (gpuClamp nx (-w) state.Width)
    gpuSurfSet state sid 3 (gpuClamp ny (-h) state.Height)
    gpuSurfComposeFrame state (gpuDecorated state sid) ox oy w h
    gpuSurfComposeSlot state sid
    gpuSurfFlushDirty state
    1

// Remove a surface whoever owns it (destroy request, client reaping).
let private gpuSurfDrop (state: GpuSurfaceState) (sid: int) =
    state.ControlMask <- state.ControlMask &&& ~~~(1 <<< sid)
    gpuSurfCancelPending state sid
    let old = gpuSurfGet state sid 1
    WM.remove state.Desktop sid
    state.Graph <- None
    state.Hidden <- state.Hidden &&& ~~~(1 <<< sid)
    state.WindowsChanged <- true
    Option.iter (fun (chrome: DesktopHost.Chrome) -> chrome.Nodes.[sid] <- None) state.Chrome
    gpuSurfSet state sid 0 0
    gpuSurfSet state sid 1 0
    state.Titles.[sid] <- ""
    gpuSurfComposeSlot state sid
    gpuSurfFlushDirty state
    gpuSurfRelease state old
    1

let private gpuSurfDestroy (state: GpuSurfaceState) (owner: int) (sid: int) =
    if gpuSurfMine state sid owner = 0 then 0 else gpuSurfDrop state sid

let GPU_SET_BRIGHTNESS = 17
let GPU_DEMO_REAPED = 18
let GPU_DEMO_REPORT = 19

// Panic rendering must not follow the temporary console drawing target.
let mutable gpuScanAddr : KPtr = kptrNull
let mutable gpuScanStride = 0
let mutable gpuScanW = 0
let mutable gpuScanH = 0

let private gpuTypedMsg payload length size hdr =
    length = size && compMsgOk payload hdr = 1

// Clear RGB and output grant, then tag/RGB and two signed XY pairs
// (three for triangles). A clip, triangle and two fills fit in 64 bytes.
let private gpuRenderBatch (seam: RenderTable) (client: int) buf payload length =
    let clear = kRd32 payload 4<bytes>
    let mutable offset = 12
    let mutable count = 0
    let mutable hasGeometry = false
    let mutable valid = clear >>> 24 = 0 && length % 4 = 0
    let mutable pixels = 0
    // Records are word-aligned. Validate the whole stream before reading
    // any coordinates or allocating the device owner's command array.
    while valid && offset < length do
        let tag = kRd32 payload (offset * 1<bytes>)
        let kind = tag >>> 24
        if kind = 0 || kind = 1 then hasGeometry <- true
        elif kind = 3 then
            let w = tag &&& 255
            let h = (tag >>> 8) &&& 65535
            pixels <- pixels + w * h
            valid <- w > 0 && w <= 160 && h > 0 && h <= 120 && pixels <= 19200
            hasGeometry <- true
        elif kind = 4 then
            valid <- length - offset >= 16 && (kRd32 payload ((offset + 12) * 1<bytes>) &&& ~~~127) = 0
            hasGeometry <- true
        elif tag <> 0x02000000 then valid <- false
        offset <- offset + (if kind = 1 || kind = 4 then 16 else 12)
        count <- count + 1
    if not valid || not hasGeometry || offset <> length then false
    else
        offset <- 12
        let commands = Array.init count (fun _ ->
            let p = kAdd payload (offset * 1<bytes>)
            let tag = kRd32 p 0<bytes>
            let rgb = tag &&& 0xffffff
            let a = kRd32 p 4<bytes>
            let b = kRd32 p 8<bytes>
            let x v = (v <<< 16) >>> 16
            let y v = v >>> 16
            offset <- offset + 12
            if tag >>> 24 = 1 then
                let c = kRd32 p 12<bytes>
                offset <- offset + 4
                Rbt.Renderer.Virgl.Triangle (x a, y a, x b, y b, x c, y c, rgb)
            elif tag >>> 24 = 2 then Rbt.Renderer.Virgl.SetClip (x a, y a, x b, y b)
            elif tag >>> 24 = 3 then Rbt.Renderer.Virgl.Image (x a, y a, x b, y b, rgb &&& 255, rgb >>> 8)
            elif tag >>> 24 = 4 then
                offset <- offset + 4
                Rbt.Renderer.Virgl.Glyph (x a, y a, x b, y b, kRd32 p 12<bytes>, rgb)
            else Rbt.Renderer.Virgl.FillRect (x a, y a, x b, y b, rgb))
        vgpuRenderSolidsFor seam client buf clear commands

let private gpuEventRing (state: GpuSurfaceState) sid =
    let owner = gpuSurfGet state sid 7
    if owner > 0 then state.Clients.[owner - 1].Port.Output else 0L<sendendpoint>

let private gpuEventAlloc (output: SendEndpoint) size priority =
    let reserve = if priority then 0 else 64
    if endpointSendRoom output >= 1 + size / 4 + reserve then msgAlloc size else 0

let private gpuEventSend (output: SendEndpoint) msg =
    let receiver = endpointReceiverForSend output
    let sent = endpointTrySendRecordTo output receiver (msgPayloadK msg) (msgSize msg * 1<bytes>)
    msgRelease msg
    sent = 1

// The endpoint copies the complete record before returning. Use dedicated
// scratch, not a message allocation or the still-live request payload.
let private gpuControlSend state sid size hdr fill =
    let tx = gpuEventRing state sid
    let payload = kAdd state.Surfaces 4032<bytes>
    fill (compMsgInit payload hdr)
    endpointTrySendRecordTo tx (endpointReceiverForSend tx) payload (size * 1<bytes>) = 1

let private gpuEventFocus state sid focused =
    gpuControlSend state sid COMP_EV_FOCUS_SIZE COMP_EV_FOCUS_HDR (fun p ->
        let mutable e = kStruct<CompEvFocus> p
        e.Sid <- gpuSurfToken state sid
        e.In <- focused
        e.Tsc <- int64 (cycles ()))

let private gpuEventConfigure state sid =
    gpuControlSend state sid COMP_EV_CONFIGURE_SIZE COMP_EV_CONFIGURE_HDR (fun p ->
        let mutable e = kStruct<CompEvConfigure> p
        let struct (w, h) = gpuBufferSize state sid
        e.Sid <- gpuSurfToken state sid
        e.W <- w
        e.H <- h
        e.Serial <- gpuSurfGet state sid gpuSurfSerial
        e.States <- (if sid = (WM.focused state.Desktop) then COMP_ST_FOCUSED else 0) |||
                    (if gpuSurfGet state sid gpuSurfFull <> 0 then COMP_ST_MAXIMIZED else 0)
        e.Pad <- 0
        e.Tsc <- int64 (cycles ()))

let private gpuEventClose state sid =
    gpuControlSend state sid COMP_EV_CLOSE_SIZE COMP_EV_CLOSE_HDR (fun p ->
        let mutable e = kStruct<CompEvClose> p
        e.Sid <- gpuSurfToken state sid
        e.Pad <- 0
        e.Tsc <- int64 (cycles ()))

// Control events are retried even when no input is arriving. Geometry
// requests coalesce to the newest serial; a focus-out must not be coalesced
// away because the guest uses it to release held keys and buttons.
let private gpuEventControl (state: GpuSurfaceState) sid =
    let mutable focus = gpuSurfGet state sid gpuSurfFocusPending
    if focus <> 0 then
        if (focus &&& 1) <> 0 && gpuEventFocus state sid 0 then focus <- focus &&& (~~~1)
        if focus = 2 && gpuEventFocus state sid 1 then focus <- 0
        gpuSurfSet state sid gpuSurfFocusPending focus
    if gpuSurfGet state sid gpuSurfConfigPending = 1 && (sid <> state.DragSid || state.DragEdges = 0u) && gpuEventConfigure state sid then
        gpuSurfSet state sid gpuSurfConfigPending 0
    if gpuSurfGet state sid gpuSurfClosePending = 1 && gpuEventClose state sid then
        gpuSurfSet state sid gpuSurfClosePending 0
    let bit = 1 <<< sid
    if focus <> 0 || gpuSurfGet state sid gpuSurfConfigPending <> 0 || gpuSurfGet state sid gpuSurfClosePending <> 0 then
        state.ControlMask <- state.ControlMask ||| bit
    else state.ControlMask <- state.ControlMask &&& ~~~bit


let private gpuSetWindowFocus (state: GpuSurfaceState) sid raiseToFront =
    let old = (WM.focused state.Desktop)
    if sid <> old then
        WM.focus state.Desktop sid |> ignore
        state.WindowsChanged <- true
        state.GrabSid <- -1
        state.DragSid <- -1
        state.Buttons <- 0
        if old >= 0 then
            gpuSurfSet state old gpuSurfFocusPending 1
            gpuEventControl state old
            gpuSurfComposeSlot state old
        else
            // The console saw the modifiers pressed before this focus change.
            for usage = 0xE0 to 0xE7 do
                if (state.ConsoleMods &&& (1 <<< (usage - 0xE0))) <> 0 then
                    inputSendKey state.ConsoleOutput 0 usage 0
            state.ConsoleMods <- 0
    // A click or panel activation can raise an already hover-focused window.
    let raiseNow = raiseToFront && sid >= 0 &&
                   (sid <> old || (state.FocusFollowsMouse && WM.item state.Desktop 0 <> sid))
    if raiseNow then
        WM.raiseWindow state.Desktop sid
        state.WindowsChanged <- true
        state.Graph <- None
    if sid >= 0 && sid <> old then
        gpuSurfSet state sid gpuSurfFocusPending (gpuSurfGet state sid gpuSurfFocusPending ||| 2)
        gpuEventControl state sid
    if sid >= 0 && (sid <> old || raiseNow) then gpuSurfComposeSlot state sid

let private gpuWindowFocus state sid = gpuSetWindowFocus state sid true

let private shellCaptures (state: GpuSurfaceState) y =
    match state.Shell with
    | Some _ -> match state.Layer with Some layer -> Shell.captures layer state.PointerX y | None -> false
    | None -> match state.Overlay with Some ov -> ov.Captures state.PointerX y | None -> false

let private gpuWindowHit (state: GpuSurfaceState) px py =
    if shellCaptures state py then -1
    else
        let pick s =
            let inside =
                if gpuDecorated state s then Window.contains (gpuNode state s) px py
                else Scene.contains (gpuSurfGet state s 2) (gpuSurfGet state s 3)
                         (gpuSurfGet state s 4) (gpuSurfGet state s 5) px py
            if inside then Some s else None
        match Graph.hit (gpuScene state) pick with
        | Some s when gpuSurfGet state s gpuSurfWindow = 1 -> s
        | _ -> -1

let private gpuWindowContent (state: GpuSurfaceState) sid =
    if sid < 0 then false
    else
        let x = gpuSurfGet state sid 2
        let y = gpuSurfGet state sid 3
        Composit.ScenePolicy.contains x y (gpuSurfGet state sid 4) (gpuSurfGet state sid 5) state.PointerX state.PointerY

let private gpuCursorRefresh (state: GpuSurfaceState) () =
    if state.PointerOn then
        let s = if state.GrabSid >= 0 then state.GrabSid else gpuWindowHit state state.PointerX state.PointerY
        let hidden = s >= 0 && (state.GrabSid >= 0 || gpuWindowContent state s) &&
                     (gpuSurfGet state s gpuSurfFlags &&& COMP_F_HIDE_POINTER) <> 0
        if state.PointerHidden <> hidden then
            state.PointerHidden <- hidden
            gpuSurfComposeBox state state.PointerX state.PointerY (state.PointerX + state.Cursor.W) (state.PointerY + state.Cursor.H)

let private gpuViewport (state: GpuSurfaceState) sid =
    putS "[GFX] guest viewport "
    putd (gpuSurfGet state sid 2)
    putc 32
    putd (gpuSurfGet state sid 3)
    putc 32
    putd (gpuSurfGet state sid 4)
    putc 32
    putd (gpuSurfGet state sid 5)
    nl ()

let private gpuWindowLimits (state: GpuSurfaceState) flags =
    if (flags &&& COMP_F_DECORATED) <> 0 then
        let struct (left, title, border) = frameInsets ()
        let top =
            title +
            (match state.Layer with
             | Some layer -> Shell.reservedTop layer
             | None -> match state.Overlay with Some ov -> ov.TopInset | None -> 0)
        struct (left, top, state.Width - left - border, state.Height - top - border)
    else struct (0, 0, state.Width, state.Height)

// The limit is on content size, not the range the window can move through.
let private gpuWindowSizeLimit state flags w h =
    if gpuDesktopNegotiatesSize state flags then struct (gpuMin w gpuDesktopMaxW, gpuMin h gpuDesktopMaxH)
    else struct (w, h)

let private gpuWindowMoveLocked (state: GpuSurfaceState) sid nx ny =
    let x = gpuSurfGet state sid 2
    let y = gpuSurfGet state sid 3
    let w = gpuSurfGet state sid 4
    let h = gpuSurfGet state sid 5
    let struct (lx, ly, mw, mh) = gpuWindowLimits state (gpuSurfGet state sid gpuSurfFlags)
    let nx = gpuClamp nx lx (lx + mw - w)
    let ny = gpuClamp ny ly (ly + mh - h)
    if nx <> x || ny <> y then
        gpuSurfSet state sid 2 nx
        gpuSurfSet state sid 3 ny
        gpuCursorRefresh state ()
        gpuSurfComposeFrame state (gpuDecorated state sid) x y w h
        gpuSurfComposeSlot state sid
        gpuViewport state sid

// A new serial invalidates parked frames before changing the requested
// size. The shown buffer keeps its own size and stride until a valid
// replacement arrives; blitting clips to both sizes.
let private gpuWindowGeometry (state: GpuSurfaceState) sid full x y w h =
    let oldFull = gpuSurfGet state sid gpuSurfFull
    let ox = gpuSurfGet state sid 2
    let oy = gpuSurfGet state sid 3
    let ow = gpuSurfGet state sid 4
    let oh = gpuSurfGet state sid 5
    if x <> ox || y <> oy || w <> ow || h <> oh || full <> oldFull then
        let decorated = gpuDecorated state sid
        if not (gpuFixedProjection state sid) then
            gpuSurfCancelPending state sid
            gpuSurfSet state sid gpuSurfAwaitFrame 1
            state.NextSerial <- state.NextSerial + 1
            gpuSurfSet state sid gpuSurfSerial state.NextSerial
        gpuSurfSet state sid 2 x
        gpuSurfSet state sid 3 y
        gpuSurfSet state sid 4 w
        gpuSurfSet state sid 5 h
        gpuSurfSet state sid gpuSurfFull full
        gpuSurfSet state sid gpuSurfConfigPending 1
        gpuCursorRefresh state ()
        gpuSurfComposeFrame state decorated ox oy ow oh
        gpuSurfComposeSlot state sid
        if sid <> state.DragSid || state.DragEdges = 0u then gpuViewport state sid
        gpuEventControl state sid

let private gpuWindowFullscreen (state: GpuSurfaceState) sid =
    if state.DragSid = sid then state.DragSid <- -1
    if gpuSurfGet state sid gpuSurfFull = 0 then
        gpuSurfSet state sid gpuSurfRestoreX (gpuSurfGet state sid 2)
        gpuSurfSet state sid gpuSurfRestoreY (gpuSurfGet state sid 3)
        gpuSurfSet state sid gpuSurfRestoreW (gpuSurfGet state sid 4)
        gpuSurfSet state sid gpuSurfRestoreH (gpuSurfGet state sid 5)
        if state.ApplicationDesktop && gpuDecorated state sid then
            let flags = gpuSurfGet state sid gpuSurfFlags
            let struct (x, y, mw, mh) = gpuWindowLimits state flags
            let struct (w, h) = gpuWindowSizeLimit state flags mw mh
            gpuWindowGeometry state sid gpuSurfMaximized x y w h
        else
            let struct (w, h) = gpuWindowSizeLimit state (gpuSurfGet state sid gpuSurfFlags) state.Width state.Height
            gpuWindowGeometry state sid 1 0 0 w h
    else
        let flags = gpuSurfGet state sid gpuSurfFlags
        let struct (lx, ly, mw, mh) = gpuWindowLimits state flags
        let struct (w, h) = gpuWindowSizeLimit state flags (gpuMin mw (gpuSurfGet state sid gpuSurfRestoreW))
                                                         (gpuMin mh (gpuSurfGet state sid gpuSurfRestoreH))
        let x = gpuClamp (gpuSurfGet state sid gpuSurfRestoreX) lx (lx + mw - w)
        let y = gpuClamp (gpuSurfGet state sid gpuSurfRestoreY) ly (ly + mh - h)
        gpuWindowGeometry state sid 0 x y w h

let private gpuWindowResizeLocked (state: GpuSurfaceState) sid w h =
    let flags = gpuSurfGet state sid gpuSurfFlags
    let struct (lx, ly, mw, mh) = gpuWindowLimits state flags
    let struct (maxW, maxH) = gpuWindowSizeLimit state flags mw mh
    if w < gpuWindowMin || h < gpuWindowMin || w > maxW || h > maxH then 0
    else
        let x = gpuClamp (gpuSurfGet state sid 2) lx (lx + mw - w)
        let y = gpuClamp (gpuSurfGet state sid 3) ly (ly + mh - h)
        gpuWindowGeometry state sid 0 x y w h
        1

let private gpuWindowCreate (state: GpuSurfaceState) owner flags hintX hintY w h =
    let struct (lx, ly, mw, mh) = gpuWindowLimits state flags
    let struct (maxW, maxH) = gpuWindowSizeLimit state flags state.Width state.Height
    let decorated = (flags &&& COMP_F_DECORATED) <> 0
    if w < gpuWindowMin || h < gpuWindowMin || w > maxW || h > maxH then -1
    else
        // A scanout-sized guest still works on small hosts: it starts
        // fullscreen when the requested content plus frame does not fit.
        let full = decorated && (w > mw || h > mh)
        if full && (w <> state.Width || h <> state.Height) then -1
        elif mw < gpuWindowMin || mh < gpuWindowMin then -1
        else
            let x = if full then 0 else gpuClamp hintX lx (lx + mw - w)
            let y = if full then 0 else gpuClamp hintY ly (ly + mh - h)
            let sid = gpuSurfCreate state owner x y w h
            if sid >= 0 then
                gpuSurfSet state sid gpuSurfWindow 1
                gpuSurfSet state sid gpuSurfFlags flags
                if gpuFixedProjection state sid then
                    gpuSurfSet state sid gpuSurfBufW w
                    gpuSurfSet state sid gpuSurfBufH h
                if full then
                    gpuSurfSet state sid gpuSurfFull 1
                    gpuSurfSet state sid gpuSurfRestoreX lx
                    gpuSurfSet state sid gpuSurfRestoreY ly
                    gpuSurfSet state sid gpuSurfRestoreW mw
                    gpuSurfSet state sid gpuSurfRestoreH mh
                gpuSurfSet state sid gpuSurfConfigPending 1
                if (flags &&& COMP_F_NO_FOCUS) = 0 then gpuWindowFocus state sid
                else gpuSurfComposeSlot state sid
                gpuCursorRefresh state ()
                gpuSurfFlushDirty state
                gpuViewport state sid
                if (flags &&& COMP_F_NO_FOCUS) <> 0 then gpuEventControl state sid
            sid

let private gpuEligible state =
    let mutable mask = 0
    for s = 0 to gpuSurfMax - 1 do
        if gpuSurfGet state s gpuSurfWindow = 1 && (gpuSurfGet state s gpuSurfFlags &&& COMP_F_NO_FOCUS) = 0 then
            mask <- mask ||| (1 <<< s)
    mask &&& ~~~state.Hidden

let private gpuWindowDrop (state: GpuSurfaceState) sid =
    if (WM.focused state.Desktop) = sid then
        let next =
            if state.ApplicationDesktop then
                WM.replacement state.Desktop sid (gpuEligible state)
            else -1
        gpuWindowFocus state next
    if state.GrabSid = sid then
        state.GrabSid <- -1
        state.Buttons <- 0
    if state.DragSid = sid then state.DragSid <- -1
    let rc = gpuSurfDrop state sid
    gpuCursorRefresh state ()
    gpuSurfFlushDirty state
    rc

let private gpuEventKey (state: GpuSurfaceState) sid code value stamp mods =
    let ring = gpuEventRing state sid
    let msg = gpuEventAlloc ring COMP_EV_KEY_SIZE false
    if msg = 0 then false
    else
        let mutable e = kStruct<CompEvKey> (compMsgInit (msgPayloadK msg) COMP_EV_KEY_HDR)
        e.Sid <- gpuSurfToken state sid
        e.Code <- code
        e.Tsc <- stamp
        e.Value <- value
        e.Mods <- mods
        gpuEventSend ring msg

let private gpuEventPointer (state: GpuSurfaceState) sid stamp priority =
    let ring = gpuEventRing state sid
    let msg = gpuEventAlloc ring COMP_EV_POINTER_SIZE priority
    if msg > 0 then
        let mutable e = kStruct<CompEvPointer> (compMsgInit (msgPayloadK msg) COMP_EV_POINTER_HDR)
        e.Sid <- gpuSurfToken state sid
        e.X <- gpuClamp (state.PointerX - gpuSurfGet state sid 2) 0 (gpuSurfGet state sid 4 - 1) <<< 8
        e.Y <- gpuClamp (state.PointerY - gpuSurfGet state sid 3) 0 (gpuSurfGet state sid 5 - 1) <<< 8
        e.Tsc <- stamp
        e.Buttons <- state.Buttons
        let _ = gpuEventSend ring msg
        ()

let private gpuEventButton (state: GpuSurfaceState) sid button value stamp =
    let ring = gpuEventRing state sid
    let msg = gpuEventAlloc ring COMP_EV_BUTTON_SIZE true
    if msg = 0 then false
    else
        let mutable e = kStruct<CompEvButton> (compMsgInit (msgPayloadK msg) COMP_EV_BUTTON_HDR)
        e.Sid <- gpuSurfToken state sid
        e.Code <- 0x110 + button
        e.Tsc <- stamp
        e.Value <- value
        e.Pad <- 0
        gpuEventSend ring msg

let private gpuEventAxis (state: GpuSurfaceState) sid wheel hwheel stamp =
    let ring = gpuEventRing state sid
    let msg = gpuEventAlloc ring COMP_EV_AXIS_SIZE false
    if msg > 0 then
        let mutable e = kStruct<CompEvAxis> (compMsgInit (msgPayloadK msg) COMP_EV_AXIS_HDR)
        e.Sid <- gpuSurfToken state sid
        e.Wheel <- wheel
        e.HWheel <- hwheel
        e.Tsc <- stamp
        e.Pad <- 0
        let _ = gpuEventSend ring msg
        ()

let private gpuWindowKey (state: GpuSurfaceState) (source: GpuInputSource) header usage value stamp =
    let modifier = if usage >= 0xE0 && usage <= 0xE7 then 1 <<< (usage - 0xE0) else 0
    if modifier <> 0 then
        source.Mods <- if value = 0 then source.Mods &&& (~~~modifier) else source.Mods ||| modifier
    if source.EatKey <> 0 && usage = source.EatKey then
        if value = 0 then source.EatKey <- 0
    elif (WM.focused state.Desktop) < 0 then
        if not state.ApplicationDesktop && usage <= 0xFF then
            state.ConsoleMods <-
                if value = 0 then state.ConsoleMods &&& (~~~modifier) else state.ConsoleMods ||| modifier
            inputSendAt state.ConsoleOutput header value (stamp * 1L<tsc>)
    else
        let sid = (WM.focused state.Desktop)
        let alt = (source.Mods &&& 0x44) <> 0
        let ctrl = (source.Mods &&& 0x11) <> 0
        if value = 1 && alt && ctrl && usage = 0x29 then
            source.EatKey <- usage
            gpuWindowFocus state -1
        elif value = 1 && alt && usage = 0x28 then
            source.EatKey <- usage
            gpuWindowFullscreen state sid
        elif gpuSurfGet state sid gpuSurfFocusPending = 0 then
            let code = inputEvdevKey usage
            if code > 0 && not (gpuEventKey state sid code value stamp source.Mods) then
                // Never leave the guest with a lost modifier/key release.
                gpuWindowFocus state -1

let private gpuPointerReady state sid =
    if gpuSurfGet state sid gpuSurfConfigPending = 1 &&
       gpuDesktopNegotiatesSize state (gpuSurfGet state sid gpuSurfFlags) then
        // Do not queue coordinates for the new content size before CONFIGURE.
        gpuEventControl state sid
        gpuSurfGet state sid gpuSurfConfigPending = 0
    else true

// Hit the whole frame, but only forward pointer coordinates inside the client.
// Keep the last focus on the background and during panel/menu interaction.
let private gpuPointerFocus (state: GpuSurfaceState) sid =
    if state.FocusFollowsMouse && sid >= 0 && state.GrabSid < 0 && state.DragSid < 0 &&
       state.PopupBottom = 0 && (gpuSurfGet state sid gpuSurfFlags &&& COMP_F_NO_FOCUS) = 0 then
        gpuSetWindowFocus state sid false
        true
    else false

let private gpuPointerDeliver (state: GpuSurfaceState) stamp moved =
    let sid = if state.GrabSid >= 0 then state.GrabSid else gpuWindowHit state state.PointerX state.PointerY
    if sid >= 0 then
        let focused = sid = WM.focused state.Desktop || (moved && gpuPointerFocus state sid)
        if focused && gpuSurfGet state sid gpuSurfFocusPending = 0 &&
           (state.GrabSid >= 0 || gpuWindowContent state sid) && gpuPointerReady state sid then
            gpuEventPointer state sid stamp false

let private gpuPointerPending (source: GpuInputSource) =
    source.Dx <> 0 || source.Dy <> 0 || source.AbsX >= 0 || source.AbsY >= 0

let private gpuPointerCoordinate limit previous relative absolute =
    if absolute < 0 then gpuClamp (previous + relative) 0 (limit - 1)
    else int ((int64 absolute * int64 (limit - 1) + 16383L) / 32767L)

let private gpuComposeOverlay (state: GpuSurfaceState) (ov: HostedOverlay) =
    gpuSurfComposeBox state 0 0 state.Width ov.TopInset
    let struct (right, bottom) = ov.PopupBounds ()
    gpuSurfComposeBox state 0 ov.TopInset (max right state.PopupRight) (max bottom state.PopupBottom)
    state.PopupRight <- right
    state.PopupBottom <- bottom

let private gpuNoteInput (state: GpuSurfaceState) stamp =
    if stamp > 0L then
        let elapsed = int64 (cycles ()) - stamp
        if elapsed > state.MaxInputUs * int64 tscPerUs then
            state.MaxInputUs <- elapsed / int64 (max 1 tscPerUs)

let private gpuPointerApply (state: GpuSurfaceState) (source: GpuInputSource) stamp =
    if gpuPointerPending source || not state.PointerOn then
        gpuNoteInput state stamp
        let ox = state.PointerX
        let oy = state.PointerY
        let first = not state.PointerOn
        let redrawOld = state.PointerOn && not state.PointerHidden
        state.PointerX <- gpuPointerCoordinate state.Width ox source.Dx source.AbsX
        state.PointerY <- gpuPointerCoordinate state.Height oy source.Dy source.AbsY
        source.Dx <- 0
        source.Dy <- 0
        source.AbsX <- -1
        source.AbsY <- -1
        state.PointerOn <- true
        let s = state.DragSid
        if s >= 0 && state.DragEdges <> 0u then
            let flags = gpuSurfGet state s gpuSurfFlags
            let struct (lx, ly, mw, mh) = gpuWindowLimits state flags
            // The edge opposite the grab stays fixed, including at the screen boundary.
            let roomW = if state.DragEdges &&& 4u <> 0u then state.DragLeft + state.DragWidth - lx else lx + mw - state.DragLeft
            let roomH = if state.DragEdges &&& 1u <> 0u then state.DragTop + state.DragHeight - ly else ly + mh - state.DragTop
            let struct (maxW, maxH) = gpuWindowSizeLimit state flags roomW roomH
            let struct (x, y, w, h) =
                Composit.ResizeGeometry.resize state.DragEdges state.DragLeft state.DragTop state.DragWidth state.DragHeight
                    (state.PointerX - state.DragX) (state.PointerY - state.DragY) gpuWindowMin gpuWindowMin maxW maxH
            gpuWindowGeometry state s 0 x y w h
        elif s >= 0 then gpuWindowMoveLocked state s (state.PointerX - state.DragX) (state.PointerY - state.DragY)
        gpuCursorRefresh state ()
        if redrawOld then gpuSurfComposeBox state ox oy (ox + state.Cursor.W) (oy + state.Cursor.H)
        if not state.PointerHidden then
            gpuSurfComposeBox state state.PointerX state.PointerY (state.PointerX + state.Cursor.W) (state.PointerY + state.Cursor.H)
        match state.Layer with
        | Some layer when s < 0 && state.GrabSid < 0 -> Shell.panelMove layer state.PointerX state.PointerY
        | None when s < 0 && state.GrabSid < 0 ->
            match state.Overlay with
            | Some ov ->
                if ov.Move state.PointerX state.PointerY then
                    gpuComposeOverlay state ov
            | None -> ()
        | _ -> ()
        if s < 0 then gpuPointerDeliver state stamp (first || ox <> state.PointerX || oy <> state.PointerY)

let private gpuOverlayAction (state: GpuSurfaceState) (act: HostedOverlayAction) =
    match act with
    | OverlayNone -> ()
    | OverlayFocusWindow sid ->
        if gpuSurfOk state sid = 1 && gpuSurfGet state sid gpuSurfWindow = 1 then
            state.Hidden <- state.Hidden &&& ~~~(1 <<< sid)
            state.Graph <- None
            gpuWindowFocus state sid
    | OverlayFocusOrOpen (title, onExisting, onOpen) ->
        let mutable existing = -1
        if title <> "" then
            for sid = 0 to gpuSurfMax - 1 do
                if gpuSurfOk state sid = 1 && gpuSurfGet state sid gpuSurfWindow = 1 && gpuTitle state sid = title then
                    existing <- sid
        if existing >= 0 then
            state.Hidden <- state.Hidden &&& ~~~(1 <<< existing)
            state.Graph <- None
            gpuWindowFocus state existing
            onExisting ()
        else
            match onOpen () with
            | Some port -> state.PendingAttach <- Some port
            | None -> ()

let private gpuWindowButton (state: GpuSurfaceState) button down stamp =
    gpuNoteInput state stamp
    if state.GrabSid < 0 && state.DragSid < 0 && shellCaptures state state.PointerY then
        match state.Layer with
        | Some layer when button = 0 ->
            Shell.panelButton layer state.PointerX state.PointerY (down = 1) |> ignore
            gpuCursorRefresh state ()
        | None when button = 0 ->
            match state.Overlay with
            | Some ov ->
                let act = ov.Button state.PointerX state.PointerY (down = 1)
                gpuOverlayAction state act
                if down = 1 then gpuComposeOverlay state ov
                gpuCursorRefresh state ()
            | None -> ()
        | _ -> ()
    elif button >= 0 && button < 5 then
        match state.Overlay with
        | Some ov when down = 1 && ov.Dismiss () -> gpuComposeOverlay state ov
        | _ -> ()
        let mask = 1 <<< button
        let sid = if state.GrabSid >= 0 then state.GrabSid else gpuWindowHit state state.PointerX state.PointerY
        if button = 0 && down = 0 && state.DragSid >= 0 then
            let s = state.DragSid
            let resized = state.DragEdges <> 0u
            state.DragSid <- -1
            if resized && gpuSurfGet state s gpuSurfConfigPending = 1 then
                gpuViewport state s
                gpuEventControl state s
            gpuPointerFocus state sid |> ignore
        elif state.DragSid < 0 then
            let mutable decoration = false
            if down = 1 && button = 0 && state.GrabSid < 0 then
                if sid < 0 then gpuWindowFocus state -1
                elif (gpuSurfGet state sid gpuSurfFlags &&& COMP_F_NO_FOCUS) = 0 then
                    gpuWindowFocus state sid
                    // wm2's resize child overlaps the client. Hit-test chrome
                    // before forwarding an otherwise ordinary content press.
                    if gpuDecorated state sid then
                        decoration <- true
                        let x = gpuSurfGet state sid 2
                        let y = gpuSurfGet state sid 3
                        let w = gpuSurfGet state sid 4
                        let h = gpuSurfGet state sid 5
                        let px = state.PointerX
                        let py = state.PointerY
                        match Window.hit (gpuNode state sid) px py with
                        | Scene.Minimize when state.Layer.IsSome || state.Overlay.IsSome ->
                            state.Hidden <- state.Hidden ||| (1 <<< sid)
                            state.Graph <- None
                            gpuWindowFocus state (WM.top state.Desktop (gpuEligible state))
                        | Scene.Resize edges when gpuWindowResizable state sid ->
                            state.DragSid <- sid
                            state.DragEdges <- edges
                            state.DragLeft <- x
                            state.DragTop <- y
                            state.DragWidth <- w
                            state.DragHeight <- h
                            state.DragX <- px
                            state.DragY <- py
                        | Composit.ScenePolicy.Close ->
                            gpuSurfSet state sid gpuSurfClosePending 1
                            gpuEventControl state sid
                        | Composit.ScenePolicy.Maximize -> gpuWindowFullscreen state sid
                        | Composit.ScenePolicy.Move when gpuSurfGet state sid gpuSurfFull = 0 ->
                            state.DragSid <- sid
                            state.DragEdges <- 0u
                            state.DragX <- px - x
                            state.DragY <- py - y
                        | _ -> decoration <- false
            if not decoration && sid >= 0 && sid = (WM.focused state.Desktop) && state.DragSid < 0 &&
               gpuSurfGet state sid gpuSurfFocusPending = 0 &&
               (state.GrabSid >= 0 || gpuWindowContent state sid) &&
               (down = 1 || (state.Buttons &&& mask) <> 0) then
                if gpuPointerReady state sid then
                    state.Buttons <- if down = 1 then state.Buttons ||| mask else state.Buttons &&& (~~~mask)
                    state.GrabSid <- if state.Buttons <> 0 then sid else -1
                    gpuEventPointer state sid stamp true
                    if not (gpuEventButton state sid button down stamp) then gpuWindowFocus state -1
                    elif state.FocusFollowsMouse && state.GrabSid < 0 then
                        // Finish the grab owner's release before entering the window underneath.
                        gpuPointerFocus state (gpuWindowHit state state.PointerX state.PointerY) |> ignore
                elif down = 0 then gpuWindowFocus state -1
        gpuCursorRefresh state ()

let private gpuDesktopInput (state: GpuSurfaceState) (source: GpuInputSource) header value stamp deferSyn =
    let kind = inputKind header
    let code = inputCode header
    if kind = INPUT_REL && code = 0 then source.Dx <- source.Dx + value
    elif kind = INPUT_REL && code = 1 then source.Dy <- source.Dy + value
    elif kind = INPUT_ABS && code = ABS_X then source.AbsX <- gpuClamp value 0 32767
    elif kind = INPUT_ABS && code = ABS_Y then source.AbsY <- gpuClamp value 0 32767
    elif kind <> INPUT_SYN || gpuPointerPending source then
        if kind = INPUT_KEY then
            if gpuPointerPending source then gpuPointerApply state source stamp
            gpuWindowKey state source header code value stamp
            gpuCursorRefresh state ()
        elif kind = INPUT_SYN then
            if not deferSyn then gpuPointerApply state source stamp
        elif kind = INPUT_BTN then
            gpuPointerApply state source stamp
            gpuWindowButton state code (if value = 0 then 0 else 1) stamp
        elif kind = INPUT_REL && (code = 6 || code = 8) then
            gpuPointerApply state source stamp
            let s = if state.GrabSid >= 0 then state.GrabSid else gpuWindowHit state state.PointerX state.PointerY
            if s >= 0 && s = (WM.focused state.Desktop) && (state.GrabSid >= 0 || gpuWindowContent state s) &&
               gpuSurfGet state s gpuSurfFocusPending = 0 && gpuPointerReady state s then
                // Compositor Wheel counts toward the viewer; native REL_WHEEL
                // uses evdev direction, as does the guest after conversion.
                gpuEventAxis state s (if code = 8 then -value else 0) (if code = 6 then value else 0) stamp

let private gpuCliDropSurfaces (state: GpuSurfaceState) (owner: int) =
    let mutable s = 0
    while s < gpuSurfMax do
        if gpuSurfMine state s owner = 1 then
            let _ = if gpuSurfGet state s gpuSurfWindow = 1 then gpuWindowDrop state s else gpuSurfDrop state s
            ()
        s <- s + 1

type private GpuReceive = { mutable Source: int }

let private gpuRecv (input: GpuReceive) source event =
    Wrap(event, fun value ->
        input.Source <- source
        value)

// Control records must be retried when the receiving app makes room, even
// when neither the pointer nor the clock causes another compositor wake.
let private gpuControlWait (state: GpuSurfaceState) (input: GpuReceive) =
    let mutable extra = if state.FenceMask = 0 then Never else gpuRecv input -11 (gpuFenceEvent state.FenceEpoch)
    let mutable due = deadlineNever
    let mutable mask = state.FenceMask
    while mask <> 0 do
        let sid = gpuFirstSlot mask
        mask <- mask &&& (mask - 1)
        due <- deadlineEarliest due (kRdDeadline state.Surfaces (gpuSurfOff sid gpuSurfFenceDeadline))
    mask <- state.ControlMask
    while mask <> 0 do
        let sid = gpuFirstSlot mask
        mask <- mask &&& (mask - 1)
        let size =
            if gpuSurfGet state sid gpuSurfFocusPending <> 0 then COMP_EV_FOCUS_SIZE
            elif gpuSurfGet state sid gpuSurfClosePending <> 0 then COMP_EV_CLOSE_SIZE
            elif sid <> state.DragSid || state.DragEdges = 0u then COMP_EV_CONFIGURE_SIZE
            else 0
        if size > 0 then
            let tx = gpuEventRing state sid
            extra <- Choose(gpuRecv input (-2 - sid) (EndpointWritable(tx, 1 + size / 4)), extra)
    struct (extra, due)

let private gpuSingleSurface (state: GpuSurfaceState) owner =
    let mutable i = 0
    while i < gpuSurfMax && gpuSurfMine state i owner = 0 do i <- i + 1
    i = gpuSurfMax

let private gpuClientSurfaces (state: GpuSurfaceState) owner =
    let mutable count = 0
    for i = 0 to gpuSurfMax - 1 do
        if gpuSurfMine state i owner = 1 then count <- count + 1
    count

let private gpuLegacyRequest (state: GpuSurfaceState) (port: GpuServerPort) owner length (payload: KPtr) =
    let op = kRd32 payload 0<bytes>
    if op = GPU_SURF_CREATE && length >= 20 then
        if gpuSingleSurface state owner then
            let sid = gpuSurfCreate state owner (kRd32 payload 4<bytes> + port.X) (kRd32 payload 8<bytes> + port.Y) (kRd32 payload 12<bytes>) (kRd32 payload 16<bytes>)
            gpuSurfToken state sid
        else -1
    elif op = GPU_SURF_MOVE && length >= 16 then
        let sid = gpuSurfResolve state owner (kRd32 payload 4<bytes>) 0
        gpuSurfMove state owner sid (kRd32 payload 8<bytes>) (kRd32 payload 12<bytes>)
    elif op = GPU_SURF_DESTROY && length >= 8 then
        gpuSurfDestroy state owner (gpuSurfResolve state owner (kRd32 payload 4<bytes>) 0)
    elif port.Demo && op = GPU_DEMO_REAPED then state.Reaped
    elif port.Demo && op = GPU_DEMO_REPORT then
        putS "[GFX] compositor client done: composes="
        putd state.Composes
        putS " bufs released by the GPU proc="
        putd state.Released
        putS " clients connected="
        putd state.Connected
        putS " reaped="
        putd state.Reaped
        nl ()
        putS "[GFX] console: rendered by the GPU proc bytes="
        putd gpuConBytes
        putS " queued="
        putdU (logRingPos - gpuLogTail)
        putS " drops="
        putdU gpuLogDrops
        nl ()
        1
    else 0

let private gpuDamageFits w h x y dw dh =
    (x = 0 && y = 0 && dw = 0 && dh = 0) ||
    (x >= 0 && y >= 0 && dw > 0 && dh > 0 && dw <= w - x && dh <= h - y)

// Internal hosted-desktop present: [op,sid,grant,serial] followed by up to
// six pairs of packed u16 corners. One record and one retained reference
// describe an atomic transition. RawSurface keeps the typed v1 protocol.
let private gpuNestedPresentOp = 22
let private gpuNestedMaxBoxes = 6

let private gpuDecodeDamage payload length w h boxes =
    gpuRegionClear boxes
    let mutable valid = length >= 24 && length <= 16 + 8 * gpuNestedMaxBoxes && length % 8 = 0
    let mutable off = 16
    while valid && off < length do
        let start = kRd32 payload (off * 1<bytes>)
        let finish = kRd32 payload ((off + 4) * 1<bytes>)
        let x0 = start &&& 65535
        let y0 = (start >>> 16) &&& 65535
        let x1 = finish &&& 65535
        let y1 = (finish >>> 16) &&& 65535
        valid <- x0 < x1 && y0 < y1 && x1 <= w && y1 <= h
        if valid then gpuRegionAdd boxes x0 y0 x1 y1
        off <- off + 8
    valid

let private gpuNestedPresent (state: GpuSurfaceState) buf owner payload length =
    let sid = if length < 24 then -1 else gpuSurfResolve state owner (kRd32 payload 4<bytes>) 1
    let accepted =
        if sid < 0 || buf = 0 || kRd32 payload 8<bytes> <> buf ||
           kRd32 payload 12<bytes> <> gpuSurfGet state sid gpuSurfSerial then false
        else
            let struct (w, h) = gpuBufferSize state sid
            let boxes = kAdd (gpuDamageStorage state.Surfaces) (3 * gpuRegionBytes)
            if not (gpuSurfFits buf (w * 4) w h && gpuDecodeDamage payload length w h boxes) then false
            else
                if gpuSurfGet state sid 9 <> 0 then
                    gpuSurfCancelPending state sid
                    gpuSurfSet state sid gpuSurfAwaitFrame 1
                gpuSurfShow state sid buf (w * 4) 0 0 0 0 boxes
                true
    if accepted then 1
    else
        gpuSurfRelease state buf
        0

let private gpuTypedPresent (state: GpuSurfaceState) buf owner (payload: KPtr) =
    let q = kStruct<CompSurfPresent> payload
    let sid = gpuSurfResolve state owner q.Sid 1
    let fence = int q.Fence
    let result =
        if sid < 0 || buf = 0 || q.Buf <> int64 buf || q.Fmt <> COMP_FMT_XRGB8888 || q.Fence <> int64 fence ||
           (state.Parent.IsSome && fence <> 0) then 0
        else
            let serial = gpuSurfGet state sid gpuSurfSerial
            let stride = q.Stride
            let x = q.Dx
            let y = q.Dy
            let dw = q.Dw
            let dh = q.Dh
            if q.Serial = serial then
                let struct (w, h) = gpuBufferSize state sid
                if not (gpuDamageFits w h x y dw dh) || not (gpuSurfFits buf stride w h) then 0
                else
                    gpuSurfSubmit state sid buf stride fence x y dw dh
                    1
            elif q.Serial >= 0 && q.Serial < serial &&
                 gpuDesktopNegotiatesSize state (gpuSurfGet state sid gpuSurfFlags) &&
                 stride > 0 && (stride &&& 3) = 0 then
                // This frame is for superseded geometry. Check that the
                // rectangle could fit its grant, not the new window size.
                let w = gpuMin gpuDesktopMaxW (stride / 4)
                let h = gpuMin gpuDesktopMaxH (bufCap buf / stride)
                if h > 0 && gpuDamageFits w h x y dw dh then 2 else 0
            else 0
    // Rejected or superseded frames cannot replace either retained buffer.
    if result <> 1 then gpuSurfRelease state buf
    result

let private gpuDesktopCompact flags w h =
    (flags &&& COMP_F_DECORATED) <> 0 && w = 320 && h = 200

// Port offsets distinguish the two trusted desktop launch lanes. They can
// open concurrently: if the compact window got here first, shift it only
// if it is still in its default position.
let private gpuPlaceDesktopSibling (state: GpuSurfaceState) =
    for sid = 0 to gpuSurfMax - 1 do
        if gpuSurfOk state sid = 1 && gpuSurfGet state sid gpuSurfWindow = 1 &&
           gpuSurfGet state sid gpuSurfFull = 0 then
            let flags = gpuSurfGet state sid gpuSurfFlags
            let w = gpuSurfGet state sid 4
            let h = gpuSurfGet state sid 5
            let port = state.Clients.[gpuSurfGet state sid 7 - 1].Port
            if port.X > 0 && gpuDesktopCompact flags w h then
                let struct (lx, ly, mw, mh) = gpuWindowLimits state flags
                let hintX = gpuDesktopStartX + port.X
                let hintY = gpuDesktopStartY + port.Y
                if gpuSurfGet state sid 2 = gpuClamp hintX lx (lx + mw - w) &&
                   gpuSurfGet state sid 3 = gpuClamp hintY ly (ly + mh - h) then
                    gpuWindowMoveLocked state sid (hintX + gpuDesktopWideOffset) hintY

let private gpuTypedHandle (state: GpuSurfaceState) (port: GpuServerPort) donor owner length (payload: KPtr) =
    let p = payload
    if gpuTypedMsg payload length COMP_SURF_CREATE_SIZE COMP_SURF_CREATE_HDR then
        let q = kStruct<CompSurfCreate> p
        if endpointReceiverForSend port.Output = donor && gpuClientSurfaces state owner < 4 then
            let flags = q.Flags
            let w = q.W
            let h = q.H
            // A launcher supplies an absolute origin. Rootless windows
            // (q.Pad = -1 or undecorated) use exact desktop coords; popups
            // pass ownerCompSid in q.Pad and offset from owner's origin.
            let x, y =
                if state.Shell.IsSome then port.X, port.Y
                elif (flags &&& COMP_F_NO_FOCUS) <> 0 && q.Pad > 0 then
                    let ownerSid = gpuSurfResolve state owner q.Pad 1
                    if ownerSid >= 0 then gpuSurfGet state ownerSid 2 + q.X, gpuSurfGet state ownerSid 3 + q.Y
                    else q.X, q.Y
                elif q.Pad = -1 || (flags &&& COMP_F_DECORATED) = 0 then q.X, q.Y
                else q.X + port.X, q.Y + port.Y
            let x =
                if q.Pad <> -1 && state.Shell.IsNone && state.ApplicationDesktop && state.DesktopWideFirst && port.X > 0 &&
                   gpuDesktopCompact flags w h then x + gpuDesktopWideOffset
                else x
            let sid = gpuWindowCreate state owner flags x y w h
            if sid >= 0 && q.Pad <> -1 && state.Shell.IsNone && state.ApplicationDesktop && port.X = 0 && (flags &&& COMP_F_DECORATED) <> 0 then
                state.DesktopWideFirst <- w >= gpuDesktopWideStartW
                if state.DesktopWideFirst then
                    gpuPlaceDesktopSibling state
                    gpuSurfFlushDirty state
            gpuSurfToken state sid
        else -1
    elif gpuTypedMsg payload length COMP_SURF_MOVE_SIZE COMP_SURF_MOVE_HDR then
        let q = kStruct<CompSurfMove> p
        let sid = gpuSurfResolve state owner q.Sid 1
        if sid < 0 || gpuSurfGet state sid gpuSurfFull <> 0 then 0
        else
            gpuWindowMoveLocked state sid q.X q.Y
            gpuSurfFlushDirty state
            1
    elif gpuTypedMsg payload length COMP_SURF_RESIZE_SIZE COMP_SURF_RESIZE_HDR then
        let q = kStruct<CompSurfResize> p
        let sid = gpuSurfResolve state owner q.Sid 1
        if sid < 0 then 0
        elif q.W = gpuSurfGet state sid 4 && q.H = gpuSurfGet state sid 5 then
            gpuSurfSet state sid gpuSurfConfigPending 1
            gpuEventControl state sid
            1
        elif not (gpuWindowResizable state sid) then 0
        else
            let rc = gpuWindowResizeLocked state sid q.W q.H
            gpuSurfFlushDirty state
            rc
    elif gpuTypedMsg payload length COMP_SURF_DESTROY_SIZE COMP_SURF_DESTROY_HDR then
        let q = kStruct<CompSurfDestroy> p
        let sid = gpuSurfResolve state owner q.Sid 1
        if sid >= 0 then gpuWindowDrop state sid else 0
    elif gpuTypedMsg payload length COMP_SURF_SET_TITLE_SIZE COMP_SURF_SET_TITLE_HDR then
        let q = kStruct<CompSurfSetTitle> p
        let sid = gpuSurfResolve state owner q.Sid 1
        if sid < 0 then 0
        else
            let len = max 0 (min 40 q.Len)
            let chars = Array.zeroCreate<char> len
            let mutable i = 0
            while i < len do
                let b = int (kRd8 payload ((16 + i) * 1<bytes>)) &&& 0xff
                chars.[i] <- if b >= 32 && b < 127 then char b else ' '
                i <- i + 1
            state.Titles.[sid] <- System.String(chars)
            state.WindowsChanged <- true
            if gpuDecorated state sid then
                gpuSurfComposeSlot state sid
                gpuSurfFlushDirty state
            1
    else 0

let private gpuServe (state: GpuSurfaceState) owner length =
    let client = state.Clients.[owner - 1]
    let port = client.Port
    if length = ENDPOINT_CLOSED then
        client.Retired <- true
        vgpuRetireRenderClient state.RenderSeam (owner - 1) |> ignore
        gpuCliDropSurfaces state owner
        gpuCloseServerPort port
        if client.Sender > 0 then
            if port.Demo then
                state.Reaped <- state.Reaped + 1
                if state.ReapWaiter <> 0 then
                    let waiter = state.Clients.[state.ReapWaiter - 1]
                    state.ReapWaiter <- 0
                    if not waiter.Retired then endpointTrySendTo waiter.Port.Response waiter.Sender (state.Reaped + 2) |> ignore
            putS "[GPU-P] client "
            putd (owner - 1)
            putS " gone: surfaces destroyed, bufs released\n"
    else
        let sender = endpointSenderForRecv port.Request
        let replyTo = endpointReceiverForSend port.Response
        if length = 0 then
            if sender > 0 && sender = replyTo && client.Sender = 0 then
                client.Sender <- sender
                if port.Demo then state.Connected <- state.Connected + 1
                endpointTrySendTo port.Response sender 3 |> ignore
        elif length < 4 || length > 64 || length &&& 3 <> 0 then
            // Invalid framing has no recoverable next-record boundary.
            client.Retired <- true
            vgpuRetireRenderClient state.RenderSeam (owner - 1) |> ignore
            gpuCliDropSurfaces state owner
            gpuCloseServerPort port
        else
            let payload = kAdd state.Surfaces 2048<bytes>
            let struct (status, grant) = endpointReadRecordBuf port.Request payload (length * 1<bytes>)
            if status = 1 then
                if client.Sender <= 0 || replyTo <> client.Sender || sender <> client.Sender then
                    gpuSurfRelease state grant
                else
                    let op = kRd32 payload 0<bytes>
                    let rc =
                        if op = drawSolids then
                            let ok =
                                port.Render && state.Parent.IsNone && length >= 12 && grant <> 0 &&
                                kRd32 payload 8<bytes> = grant && gpuRenderBatch state.RenderSeam (owner - 1) grant payload length
                            if grant <> 0 then bufRelease grant
                            if ok then 1 else 0
                        elif port.Render then
                            gpuSurfRelease state grant
                            0
                        elif port.Brightness then
                            gpuSurfRelease state grant
                            if state.Parent.IsSome || length < 8 || op <> GPU_SET_BRIGHTNESS then -1
                            else
                                let v = kRd32 payload 4<bytes>
                                if v < 0 then gpuBrightnessPct else gpuSetBrightness v
                        elif op = gpuNestedPresentOp then gpuNestedPresent state grant owner payload length
                        elif gpuTypedMsg payload length COMP_SURF_PRESENT_SIZE COMP_SURF_PRESENT_HDR then
                            gpuTypedPresent state grant owner payload
                        elif op = GPU_SURF_PRESENT && length >= 20 && kRd32 payload 8<bytes> = grant then
                            let sid = gpuSurfResolve state owner (kRd32 payload 4<bytes>) 0
                            gpuSurfPresent state owner sid grant (kRd32 payload 12<bytes>) (kRd32 payload 16<bytes>)
                        elif op = GPU_SURF_PRESENT_ZC && length >= 24 && (grant = 0 || kRd32 payload 12<bytes> = grant) then
                            let sid = gpuSurfResolve state owner (kRd32 payload 4<bytes>) 0
                            let texHandle = kRd32 payload 8<bytes>
                            let fallbackBuf = if grant <> 0 then grant else 0
                            let stride = kRd32 payload 16<bytes>
                            let fmt = kRd32 payload 20<bytes>
                            let struct (rc, _, _) = gpuSurfPresentZeroCopy state owner sid texHandle fallbackBuf stride fmt 0
                            rc
                        elif grant <> 0 then
                            gpuSurfRelease state grant
                            0
                        elif (op &&& 0xFF00) = 0x0400 then gpuTypedHandle state port sender owner length payload
                        else gpuLegacyRequest state port owner length payload
                    // Demo A needs a barrier after B's final queued grant,
                    // not just the death of the client process.
                    if port.Demo && op = GPU_DEMO_REAPED && rc = 0 && grant = 0 && state.ReapWaiter = 0 then
                        state.ReapWaiter <- owner
                    else endpointTrySendTo port.Response sender (rc + 2) |> ignore

// ============================================================================
// Kernel console as a surface (track J).  putc only appends to base.fs's
// log ring (logRingPos counts every byte ever written); nothing draws on the
// printing CPU.  The GPU proc owns the console: gpuConAdopt (at its start,
// after the bind) allocates a kernel store for the band (it can exceed a
// buf's 2 MiB) and registers it as the bottom surface. A committed line
// wakes the GPU proc, which tails the ring from
// gpuLogTail to logRingPos, renders the new bytes into the store with gfx's
// console renderer (drawing target temporarily switched to the store) and
// composes the damaged box.  When the ring has lapped the tail, the lost
// bytes are counted in gpuLogDrops and the tail jumps forward.
// ============================================================================

// Drawing target switch is local to one console drain.
let private gpuTargetPush (state: GpuSurfaceState) (addr: KPtr) stride w h =
    let previous = struct (gpuFbK (), gpuFbStride, gpuFbWidth, gpuFbHeight, gpuDirtyAny, gpuDirtyX0, gpuDirtyY0, gpuDirtyX1, gpuDirtyY1, gpuDirtyRegions)
    gpuSetFb addr
    gpuFbStride <- stride
    gpuFbWidth <- w
    gpuFbHeight <- h
    gpuDirtyRegions <- gpuDamageStorage state.Surfaces
    gpuDirtyClear ()
    previous

let private gpuTargetPop (struct (addr, stride, w, h, dirty, x0, y0, x1, y1, regions)) =
    gpuDirtyRegions <- regions
    gpuSetFb addr
    gpuFbStride <- stride
    gpuFbWidth <- w
    gpuFbHeight <- h
    gpuDirtyAny <- dirty
    gpuDirtyX0 <- x0
    gpuDirtyY0 <- y0
    gpuDirtyX1 <- x1
    gpuDirtyY1 <- y1

let private gpuConDrain (state: GpuSurfaceState) () =
    if not gpuPresentFullscreen && state.ConSid >= 0 && gpuLogAvail () > 0 then
        let w = gpuSurfGet state state.ConSid 4
        let previous = gpuTargetPush state state.ConStore (w * 4) w gpuConBandH
        conDrainQueued ()
        let regions = gpuDirtyRegions
        gpuTargetPop previous
        for i = 0 to gpuRegionCount regions - 1 do
            let struct (x0, y0, x1, y1) = gpuRegionBox regions i
            gpuSurfComposeBox state x0 (y0 + gpuConBandY) x1 (y1 + gpuConBandY)
        gpuSurfFlushDirty state

let gpuConCopyBand (store: KPtr) (w: int) (h: int) =
    let fb = gpuFbK ()
    let mutable r = 0
    while r < h do
        gpuCopySpanK (kAdd store ((r * w * 4) * 1<bytes>)) (kAdd fb (((gpuConBandY + r) * gpuFbStride) * 1<bytes>)) w
        gpuYieldPoint ()
        r <- r + 1

// The console becomes surface 0 (the bottom of the z order): called in
// gpuProc after the bind, before any client surface exists.  The band was
// drawn by gfx (separator, empty console); the copy seeds the store with it.
// The tail starts at what the ring still holds, so the band shows the end of
// the boot log.
// Start of the last n lines the ring still holds (only those can show).
let gpuConLastLines (n: int) =
    let head = logRingPos
    let lo = max 0L (head - int64 (logRingSize - 1024))
    let mutable i = max lo (head - 1L)
    let mutable k = 0
    while i > lo && k <= n do
        if gpuLogByte (i - 1L) = 10 then k <- k + 1
        if k <= n then i <- i - 1L
    i

let private gpuConAdoptAt (state: GpuSurfaceState) (store: KPtr) (w: int) (h: int) =
    gpuConCopyBand store w h
    let sid = gpuSurfCreate state 0 0 gpuConBandY w h
    if sid >= 0 then
        gpuSurfSetK state sid 8 store
        state.ConStore <- store
        state.ConSid <- sid
        conY <- conY - gpuConBandY
        gpuLogTail <- gpuConLastLines conRows
    putS "[GPU-P] console is surface "
    putd sid
    putS " band=0,"
    putd gpuConBandY
    putc 44
    putd w
    putc 44
    putd h
    putS ": the GPU proc tails the log ring and draws it\n"

let private gpuConAdopt (state: GpuSurfaceState) () =
    if gpuConBandH > 0 && state.ConSid < 0 && not (kIsNull (gpuFbK ())) then
        let w = gpuFbWidth
        let h = gpuConBandH
        let store = pageAllocContiguousK ((w * h * 4 + 4095) / 4096)
        if not (kIsNull store) then gpuConAdoptAt state store w h

let private gpuResizeWindows (state: GpuSurfaceState) w h =
    state.PointerX <- gpuMin state.PointerX (w - 1)
    state.PointerY <- gpuMin state.PointerY (h - 1)
    state.DragSid <- -1
    for sid = 0 to gpuSurfMax - 1 do
        if gpuSurfOk state sid = 1 && gpuSurfGet state sid gpuSurfWindow = 1 then
            let full = gpuSurfGet state sid gpuSurfFull
            let flags = gpuSurfGet state sid gpuSurfFlags
            let struct (lx, ly, mw, mh) = gpuWindowLimits state flags
            let struct (maxW, maxH) = gpuWindowSizeLimit state flags mw mh
            if full = 1 then
                let struct (fullW, fullH) = gpuWindowSizeLimit state flags w h
                if fullW = w && fullH = h then gpuWindowGeometry state sid full 0 0 w h
                else gpuWindowGeometry state sid gpuSurfMaximized lx ly maxW maxH
            elif full = gpuSurfMaximized then gpuWindowGeometry state sid full lx ly maxW maxH
            else
                let ow = gpuSurfGet state sid 4
                let oh = gpuSurfGet state sid 5
                let nw = gpuMin ow maxW
                let nh = gpuMin oh maxH
                let x = gpuSurfGet state sid 2
                let y = gpuSurfGet state sid 3
                if nw = ow && nh = oh then gpuWindowMoveLocked state sid x y
                else gpuWindowGeometry state sid full (gpuClamp x lx (lx + mw - nw)) (gpuClamp y ly (ly + mh - nh)) nw nh
    gpuCursorRefresh state ()

let private gpuConReflow (state: GpuSurfaceState) store w top bandH =
    let sid = state.ConSid
    let stride = w * 4<bytes>
    let previous = gpuTargetPush state store (int stride) w bandH
    let rows = (bandH - 2) / 16
    gfxFill 0 0 w 2 0x40A0FF
    conInit 0 2 (w / 8) rows 0xC0C0C0 0
    let textW = (w / 8) * 8
    let textH = rows * 16
    gfxFill textW 2 (w - textW) textH 0
    gfxFill 0 (2 + textH) w (bandH - 2 - textH) 0
    gpuLogTail <- gpuConLastLines rows
    conDrainQueued ()
    gpuTargetPop previous
    state.ConStore <- store
    gpuConBandY <- top
    gpuConBandH <- bandH
    gpuSurfSet state sid 3 top
    gpuSurfSet state sid 4 w
    gpuSurfSet state sid 5 bandH
    gpuSurfSet state sid 6 (int stride)
    gpuSurfSetK state sid 8 store

let private gpuDisplayResized (state: GpuSurfaceState) w h top store =
    state.Width <- w
    state.Height <- h
    match state.Overlay with
    | Some ov -> ov.Resize w h
    | None -> ()
    // Defer intermediate window damage until the desktop and console match
    // the new output. Negotiation and retained client buffers stay in place.
    state.Frame.Pending <- true
    gpuResizeWindows state w h
    state.Frame.Pending <- false
    if state.ApplicationDesktop then gpuSurfComposeBox state 0 0 w h
    else
        gfxDrawDemoScene ()
        gfxDrawDemoFinalFrame ()
        if state.ConSid >= 0 then gpuConReflow state store w top (h - top)
        gpuSurfOverlayBox state 0 0 w h
    gpuSurfFlushDirty state
    putS "[GPU-P] Resized "
    putd w
    putc 120
    putd h
    if state.ConSid >= 0 then
        putS " band=0,"
        putd top
        putc 44
        putd w
        putc 44
        putd (h - top)
    nl ()

let private gpuDisplayResizeMaybe (state: GpuSurfaceState) =
    if vgpuBound = 1 then
        let struct (w, h) = vgpuDisplayResize ()
        // Leave room for at least one content rectangle below window chrome.
        let struct (left, title, border) = frameInsets ()
        if w > left + border && h > title + border then
            if state.ConSid < 0 then
                if gpuSetMode w h 32 = 1 then gpuDisplayResized state w h 0 kptrNull
            else
                let top = gfxLogBandTop h
                let pages = bytesToPagesCeil (int64 w * int64 (h - top) * 4L<bytes>)
                let oldPages = bytesToPagesCeil (int64 gpuFbWidth * int64 gpuConBandH * 4L<bytes>)
                let oldStore = state.ConStore
                let store = if pages = oldPages then oldStore else pageAllocContiguousK (int pages)
                if store = kptrNull then putS "[GPU-P] No resize console memory\n"
                elif gpuSetMode w h 32 = 1 then
                    gpuDisplayResized state w h top store
                    if store <> oldStore then pageFreeContiguousK oldStore oldPages
                elif store <> oldStore then pageFreeContiguousK store pages

let private gpuSwitch state ws move =
    let current = WM.focused state.Desktop
    if move && current >= 0 then WM.moveToWorkspace state.Desktop current ws
    if WM.selectWorkspace state.Desktop ws then
        state.Graph <- None
        let next = if move && current >= 0 then current else WM.top state.Desktop (gpuEligible state)
        gpuWindowFocus state next
        state.WindowsChanged <- true
        Server.request state.Frame true

let private gpuSnap state sid direction =
    if sid >= 0 then
        let full = gpuSurfGet state sid gpuSurfFull
        if direction = Server.Restore then
            if full <> 0 then gpuWindowFullscreen state sid
        elif direction = Server.Maximize then
            if full = 0 then gpuWindowFullscreen state sid
        else
            let flags = gpuSurfGet state sid gpuSurfFlags
            let struct (x, y, w, h) = gpuWindowLimits state flags
            let struct (nx, ny, nw, nh, _) = Server.tileBounds direction x y w h
            if nw >= gpuWindowMin && nh >= gpuWindowMin then
                if full = 0 then
                    gpuSurfSet state sid gpuSurfRestoreX (gpuSurfGet state sid 2)
                    gpuSurfSet state sid gpuSurfRestoreY (gpuSurfGet state sid 3)
                    gpuSurfSet state sid gpuSurfRestoreW (gpuSurfGet state sid 4)
                    gpuSurfSet state sid gpuSurfRestoreH (gpuSurfGet state sid 5)
                gpuWindowGeometry state sid gpuSurfMaximized nx ny nw nh

let private gpuShortcut state (source: GpuInputSource) code value mods =
    match state.Layer with
    | None -> false
    | Some layer ->
        if source.EatKey = code then
            if value = 0 then source.EatKey <- 0
            true
        elif Shell.key layer (uint32 code) (value <> 0) then true
        elif value <> 1 then false
        else
            let sid = WM.focused state.Desktop
            let mutable handled = true
            if code = 15 && mods &&& 0x44 <> 0 then
                let next = WM.replacement state.Desktop sid (gpuEligible state)
                if next >= 0 then gpuWindowFocus state next
            elif mods &&& 0x88 <> 0 then
                match Server.shortcut code (mods &&& 0x22 <> 0) with
                | Server.CloseFocused when sid >= 0 ->
                    gpuSurfSet state sid gpuSurfClosePending 1
                    gpuEventControl state sid
                | Server.Snap direction -> gpuSnap state sid direction
                | Server.Workspace (ws, move) -> gpuSwitch state ws move
                | Server.Launcher -> Shell.launcher layer
                | Server.Help -> Shell.toggleHelp layer
                | _ -> handled <- false
            else handled <- false
            if handled then source.EatKey <- code
            handled

// Parent events already carry surface-local coordinates and evdev codes.
let private gpuParentEvent (state: GpuSurfaceState) (p: ParentSurface) source length deferPointer (lastPtrStamp: int64) : struct (bool * int64) =
    let data = kAdd state.Surfaces 2048<bytes>
    let mutable isPointer = false
    let mutable ptrStamp = lastPtrStamp
    if length < 12 || length > 64 || length &&& 3 <> 0 ||
       endpointReadRecord p.Events data (length * 1<bytes>) <> 1 then
        if gpuPointerPending source then gpuPointerApply state source ptrStamp
        p.Open <- false
    elif kRd32 data 8<bytes> = p.Sid then
        if gpuTypedMsg data length COMP_EV_CLOSE_SIZE COMP_EV_CLOSE_HDR then
            p.Open <- false
        elif gpuTypedMsg data length COMP_EV_CONFIGURE_SIZE COMP_EV_CONFIGURE_HDR then
            let q = kStruct<CompEvConfigure> data
            if q.Serial >= p.Serial then
                p.Serial <- q.Serial
                parentMarkDirty p 0 0 state.Width state.Height
        elif gpuTypedMsg data length COMP_EV_FOCUS_SIZE COMP_EV_FOCUS_HDR then
            if gpuPointerPending source then gpuPointerApply state source ptrStamp
            let sid = WM.focused state.Desktop
            let q = kStruct<CompEvFocus> data
            p.Focused <- q.In = 1
            if not p.Focused then
                source.EatKey <- 0
                Option.iter (fun (layer: Shell.Layer) -> Shell.dismiss layer) state.Layer
                state.Buttons <- 0
                state.DragSid <- -1
                state.GrabSid <- -1
            if sid >= 0 then
                gpuSurfSet state sid gpuSurfFocusPending (if p.Focused then gpuSurfGet state sid gpuSurfFocusPending ||| 2 else 1)
                gpuEventControl state sid
        elif p.Focused then
            if gpuTypedMsg data length COMP_EV_KEY_SIZE COMP_EV_KEY_HDR then
                if gpuPointerPending source then gpuPointerApply state source ptrStamp
                let q = kStruct<CompEvKey> data
                if not (gpuShortcut state source q.Code q.Value q.Mods) then
                    // Applying a coalesced move may have changed keyboard focus.
                    let sid = WM.focused state.Desktop
                    if sid >= 0 && gpuSurfGet state sid gpuSurfFocusPending = 0 &&
                       not (gpuEventKey state sid q.Code q.Value q.Tsc q.Mods) then gpuWindowFocus state -1
            elif gpuTypedMsg data length COMP_EV_POINTER_SIZE COMP_EV_POINTER_HDR then
                let q = kStruct<CompEvPointer> data
                source.Dx <- gpuClamp (q.X >>> 8) 0 (state.Width - 1) - state.PointerX
                source.Dy <- gpuClamp (q.Y >>> 8) 0 (state.Height - 1) - state.PointerY
                ptrStamp <- q.Tsc
                if not deferPointer then gpuPointerApply state source q.Tsc
                isPointer <- true
            elif gpuTypedMsg data length COMP_EV_BUTTON_SIZE COMP_EV_BUTTON_HDR then
                let q = kStruct<CompEvButton> data
                if gpuPointerPending source then gpuPointerApply state source q.Tsc
                gpuWindowButton state (q.Code - 0x110) q.Value q.Tsc
            elif gpuTypedMsg data length COMP_EV_AXIS_SIZE COMP_EV_AXIS_HDR then
                let q = kStruct<CompEvAxis> data
                if gpuPointerPending source then gpuPointerApply state source q.Tsc
                let sid = WM.focused state.Desktop
                match state.Layer with
                | Some layer when shellCaptures state state.PointerY ->
                    Shell.panelScroll layer state.PointerX state.PointerY (-q.Wheel) |> ignore
                | _ when sid >= 0 && gpuSurfGet state sid gpuSurfFocusPending = 0 ->
                    gpuEventAxis state sid q.Wheel q.HWheel q.Tsc
                | _ -> ()
    struct (isPointer, ptrStamp)

let private gpuStartShell state (desktop: DesktopShell) (parent: ParentSurface) =
    state.Chrome <- Some (gpuMakeChrome state)
    let request () =
        match state.Layer with Some layer -> layer.Invalid <- true | None -> ()
        Server.request state.Frame true
    let focus sid =
        if sid >= 0 && sid < gpuSurfMax && gpuSurfGet state sid 0 = 1 && WM.isVisible state.Desktop sid then
            state.Hidden <- state.Hidden &&& ~~~(1 <<< sid)
            state.Graph <- None
            gpuWindowFocus state sid
            request ()
    let mutable previousBusy = 0L
    let mutable previousTotal = 0L
    let stats () : Composit.Shell.Services.Stats =
        let mutable busy = 0L
        let mutable total = 0L
        for cpu = 0 to rtOnlineCpus - 1 do
            let counters = rtCpuSchedSnapshot cpu
            busy <- busy + int64 counters.BusyTicks
            total <- total + int64 counters.OnlineTicks
        let elapsed = total - previousTotal
        let usage = if elapsed <= 0L then 0.0 else float (busy - previousBusy) / float elapsed
        previousBusy <- busy
        previousTotal <- total
        { CpuUsage = usage; Uptime = int64 (nowMs ()) / 1000L
          MemUsed = int64 (desktop.PoolPages - pageFreeCount ()) * pageSizeL
          MemTotal = int64 desktop.PoolPages * pageSizeL }
    state.Layer <- Shell.create desktop.Server state.Width state.Height desktop.Clock stats (desktop.Current ())
                       (fun index -> desktop.Pending <- index) focus (fun ws -> gpuSwitch state ws false)
                       (fun () -> parent.Open <- false) request
    if state.Layer.IsNone then
        putS "[HOME] shell initialization failed\n"
        parent.Open <- false

let private gpuTickShell state capture =
    match state.Layer with
    | None ->
        match state.Overlay with
        | Some ov ->
            if state.WindowsChanged then
                state.WindowsChanged <- false
                let focused = WM.focused state.Desktop
                let tabs = ResizeArray<int * string * bool>()
                for rank = WM.count state.Desktop - 1 downto 0 do
                    let sid = WM.item state.Desktop rank
                    if WM.isVisible state.Desktop sid && gpuSurfGet state sid gpuSurfWindow = 1 then
                        let isFocused = sid = focused
                        tabs.Add (sid, gpuTitle state sid, isFocused)
                ov.UpdateWindows (tabs.ToArray())
            let recording = match capture with Some (c: GpuCapture) -> c.Active | None -> false
            if ov.Tick recording then
                gpuComposeOverlay state ov
        | None -> ()
    | Some layer ->
        if state.WindowsChanged then
            state.WindowsChanged <- false
            let mutable windows = []
            let focused = WM.focused state.Desktop
            for rank = WM.count state.Desktop - 1 downto 0 do
                let sid = WM.item state.Desktop rank
                if WM.isVisible state.Desktop sid && gpuSurfGet state sid gpuSurfWindow = 1 then
                    let title = gpuTitle state sid
                    let info: Shell.WindowInfo =
                        { Id = sid; Title = title; AppId = title; Focused = sid = focused }
                    windows <- info :: windows
            Shell.updateWindows layer (WM.workspace state.Desktop) windows
        if Shell.tick layer then
            layer.Invalid <- true
            Server.request state.Frame true

// The same compositor loop serves a physical output or a parent's surface.
let private gpuRun (capturePorts: CaptureServerPorts option) (ports: GpuServerPort[]) (inputs: RecvEndpoint list) console renderer audio applicationDesktop parent width height shell uiFonts themeName (overlay: HostedOverlay option) =
    putS "[GPU-P] started\n"
    bufCapStrict ()
    let activeTheme =
        match themeName with
        | "wm2" | "Wm2" | "WM2" | "" -> Composit.Shell.Theme.wm2Theme
        | "motif" | "Motif" -> Composit.Shell.Theme.motifTheme
        | "beos" | "BeOS" | "Beos" -> Composit.Shell.Theme.beosTheme
        | "modern" | "Modern" -> Composit.Shell.Theme.modernTheme
        | "amber" | "Amber" -> Composit.Shell.Theme.amberTheme
        | "slate" | "Slate" -> Composit.Shell.Theme.slateTheme
        | "neon" | "Neon" -> Composit.Shell.Theme.neonTheme
        | _ -> Composit.Shell.Theme.wm2Theme
    Composit.Shell.Theme.setTheme activeTheme
    Composit.WindowDecorations.syncFromTheme ()
    putS "[GPU-P] theme="
    putS activeTheme.Name
    nl ()
    let surfaces = pageAllocK ()
    if not (kIsNull surfaces) then
        kZero surfaces pageBytes
        let clients = Array.map (fun port -> { Port = port; Sender = 0; Retired = int64 port.Request = 0L }) ports
        let state0 = gpuSurfaceState surfaces clients console renderer applicationDesktop parent width height shell uiFonts
        let state = { state0 with Overlay = overlay }
        state.PointerX <- width / 2
        state.PointerY <- height / 2
        match shell, parent, overlay with
        | Some desktop, Some output, _ -> gpuStartShell state desktop output
        | None, _, Some ov ->
            let initial = ov.OnBoot ()
            for slot = 0 to initial.Length - 1 do
                match initial.[slot] with
                | Some bootPort when slot < clients.Length && clients.[slot].Retired ->
                    renderResetClient state.RenderSeam slot |> ignore
                    clients.[slot] <- { Port = bootPort; Sender = 0; Retired = false }
                | Some bootPort -> gpuCloseServerPort bootPort
                | None -> ()
        | _ -> ()
        if applicationDesktop then gpuSurfFlushDirty state
        else
            Server.beginFrame state.Frame
            gpuConAdopt state ()
            Server.finishFrame state.Frame
        let input = { Source = 0 }
        let capture = Option.map gpuCaptureCreate capturePorts
        let sources = Array.zeroCreate (List.length inputs)
        List.iteri (fun i rx -> sources.[i] <- { Rx = rx; Dx = 0; Dy = 0; AbsX = -1; AbsY = -1; Mods = 0; EatKey = 0 }) inputs
        let clientCount = clients.Length
        let captureIndex = clientCount + sources.Length
        let displayIndex = captureIndex + 1
        let replyIndex = displayIndex + 1
        let audioIndex = replyIndex + 1
        let overlayIndex = audioIndex + 1
        let wakes = match overlay with Some ov -> ov.Wakes | None -> [||]
        let events =
            Array.init (overlayIndex + wakes.Length) (fun i ->
                if i < clientCount then
                    let client = clients.[i]
                    if client.Retired then Never else gpuRecv input i (endpointRecvEvent client.Port.Request)
                elif i < captureIndex then gpuRecv input i (endpointRecvEvent sources.[i - clientCount].Rx)
                elif i >= overlayIndex then gpuRecv input i (fst wakes.[i - overlayIndex])
                elif i = audioIndex then gpuRecv input i (gpuAudioEvent audio)
                elif i = replyIndex then
                    match parent with
                    | Some p -> gpuRecv input i (endpointRecvEvent p.Reply)
                    | None -> Never
                elif i = displayIndex then
                    if parent.IsNone then gpuRecv input i (gpuPresentEvent state.Renderer) else Never
                else
                    match capture with
                    | Some c -> gpuRecv input i (endpointRecvEvent c.Ports.CaptureCommand)
                    | None -> Never)
        let ready = sourcesCreate events
        if state.Layer.IsSome then
            putS "[HOME] ready "; putd width; putc 32; putd height; nl ()
        let mutable running = shell.IsNone || state.Layer.IsSome
        let consoleReady = gpuRecv input -1 ConsoleOutput
        let mutable clockDue =
            if shell.IsSome || overlay.IsSome then deadlineInMs 1000L<ms> else deadlineNever
        let mutable displayDue = parent.IsNone
        while running do
            let captureDue =
                match capture with
                | Some c when c.Active -> c.Due
                | _ -> deadlineNever
            let wake =
                match parent with
                | None -> if displayDue then deadlineInUs 0L<us> else gpuPresentDeadline captureDue
                | Some p when p.InFlight -> deadlineAtUs (p.SentAt + 12000000L<us>)
                | Some p when gpuRegionCount p.Dirty > 0 ->
                    match p.Blocked with
                    | Never -> if p.Rejections = 0 then deadlineInUs 0L<us> else deadlineAtUs (p.SentAt + 16000L<us>)
                    | _ -> deadlineNever
                | Some _ -> deadlineNever
            let struct (control, fences) = gpuControlWait state input
            let extra =
                match parent with
                | Some p ->
                    match p.Blocked with
                    | Never -> control
                    | ev -> Choose(gpuRecv input -10 ev, control)
                | None when gpuPresentFullscreen || state.ConSid < 0 -> control
                | None -> match control with Never -> consoleReady | _ -> Choose(control, consoleReady)
            let due = if state.Frame.Pending then deadlineInUs 0L<us> else deadlineEarliest clockDue wake
            let msg = sourcesWait ready extra (deadlineEarliest fences due)
            let started = nowUs ()
            let displayWake = msg <> NOT_READY && input.Source = displayIndex
            if parent.IsNone then
                gpuPresentService state.Renderer displayWake
                if displayDue || displayWake then
                    displayDue <- false
                    gpuHotplugService audio
                    if vgpuBound = 1 then gpuDisplayResizeMaybe state
            if state.FenceMask <> 0 && ((msg <> NOT_READY && input.Source = -11) || deadlinePassed fences) then gpuSurfPromote state
            if msg <> NOT_READY && input.Source = -10 then
                match parent with
                | Some p ->
                    p.Blocked <- Never
                    if msg = ENDPOINT_CLOSED then p.Open <- false
                | None -> ()
            elif msg <> NOT_READY && input.Source <= -2 && input.Source > -10 then
                let sid = -2 - input.Source
                if msg = ENDPOINT_CLOSED then state.ControlMask <- state.ControlMask &&& ~~~(1 <<< sid)
                else gpuEventControl state sid
            if parent.IsNone then gpuSliceT0 <- int64 (cycles ())
            let mutable retired = false
            if msg <> NOT_READY && input.Source >= 0 then
                let i = input.Source
                if i < clientCount then
                    gpuServe state (i + 1) msg
                    retired <- clients.[i].Retired
                elif i < captureIndex then
                    let source = sources.[i - clientCount]
                    let mutable curMsg = msg
                    let mutable drained = 0
                    let mutable keepDraining = true
                    let mutable hasDeferredPtr = false
                    let mutable deferredPtrStamp = 0L
                    while keepDraining do
                        match parent with
                        | Some p ->
                            let struct (isPtr, nextStamp) = gpuParentEvent state p source curMsg true deferredPtrStamp
                            if isPtr then
                                hasDeferredPtr <- true
                                deferredPtrStamp <- nextStamp
                            keepDraining <- p.Open && isPtr && drained < 128
                        | None ->
                            if curMsg = ENDPOINT_CLOSED then
                                retired <- true
                                keepDraining <- false
                            else
                                let struct (status, value, lo, hi) = endpointTryRead3 source.Rx
                                if status = 1 then
                                    let kind = inputKind curMsg
                                    let stamp = int64 (inputStamp lo hi)
                                    let isPtr = kind = INPUT_REL || kind = INPUT_ABS || kind = INPUT_SYN
                                    if kind = INPUT_SYN then
                                        hasDeferredPtr <- true
                                        deferredPtrStamp <- stamp
                                    elif kind = INPUT_REL || kind = INPUT_ABS then
                                        deferredPtrStamp <- stamp
                                    gpuDesktopInput state source curMsg value stamp true
                                    keepDraining <- isPtr && drained < 128
                                else
                                    keepDraining <- false
                        if keepDraining then
                            let next = trySync events.[i]
                            if next = NOT_READY then keepDraining <- false
                            else
                                curMsg <- next
                                drained <- drained + 1
                    if hasDeferredPtr || gpuPointerPending source then
                        gpuPointerApply state source deferredPtrStamp
                elif i >= overlayIndex then
                    if msg = ENDPOINT_CLOSED then retired <- true
                    else
                        let handle = snd wakes.[i - overlayIndex]
                        state.PendingAttach <- handle msg
                elif i = audioIndex then
                    match audio with
                    | Some a -> mdAudioService a msg
                    | None -> ()
                    retired <- msg = ENDPOINT_CLOSED
                elif i = displayIndex then
                    if msg = ENDPOINT_CLOSED then
                        events.[i] <- gpuRecv input i (gpuPresentEvent None)
                        sourcesRefresh ready
                elif i = replyIndex then
                    match parent with
                    | Some p ->
                        state.MaxPresentUs <- max state.MaxPresentUs (int64 (started - p.SentAt))
                        p.InFlight <- false
                        if msg = 3 then p.Rejections <- 0
                        elif msg = ENDPOINT_CLOSED then p.Open <- false
                        else
                            p.Rejections <- p.Rejections + 1
                            if p.Rejections >= 3 then
                                putS "[NEST] repeated frame rejection; retiring surface\n"
                                p.Open <- false
                            else
                                p.SentAt <- started
                                parentMarkDirty p 0 0 state.Width state.Height
                    | None -> ()
                else
                    match capture with
                    | Some c -> gpuCaptureRequest c gpuFbWidth gpuFbHeight msg
                    | None -> ()
                if retired then events.[i] <- Never
            // The visible clock and statistics have a real one-second cadence;
            // unrelated traffic must not postpone their next update.
            if deadlinePassed clockDue then clockDue <- deadlineInMs 1000L<ms>
            gpuTickShell state capture
            match parent with
            | Some p ->
                if p.InFlight && started - p.SentAt >= 12000000L<us> then
                    putS "[NEST] parent stopped acknowledging frames\n"
                    p.Open <- false
                running <- p.Open
                if gpuRegionCount p.Dirty > 0 && not p.InFlight then gpuSurfFlushDirty state
            | None -> gpuConDrain state ()
            if state.Frame.Pending || (parent.IsNone && gpuDirtyAny = 1) then gpuSurfFlushDirty state
            match capture with
            | Some c when c.Attached && not state.Frame.Pending ->
                let scanout = { CapturePixels = gpuFbK (); CaptureStride = gpuFbStride * 1<bytes>
                                CaptureWidth = gpuFbWidth; CaptureHeight = gpuFbHeight }
                gpuCaptureTick c scanout captureCopyScanout
            | _ -> ()
            match capture with
            | Some c when not c.Attached && (match events.[captureIndex] with Never -> false | _ -> true) ->
                events.[captureIndex] <- Never
                retired <- true
            | _ -> ()
            match shell with
            | Some desktop when running && desktop.Pending >= 0 ->
                let index = desktop.Pending
                desktop.Pending <- -1
                let mutable slot = 0
                while slot < clientCount && not clients.[slot].Retired do slot <- slot + 1
                if slot < clientCount then
                    let launched = Rbt.Renderer.Raster.withoutDesktop (fun () -> desktop.Launch index)
                    match state.Layer with
                    | Some layer ->
                        Shell.setCatalog layer (desktop.Current ())
                        if desktop.Reopen () then Shell.launcher layer
                        layer.Invalid <- true
                    | None -> ()
                    Server.request state.Frame true
                    match launched with
                    | Some port ->
                        renderResetClient state.RenderSeam slot |> ignore
                        clients.[slot] <- { Port = port; Sender = 0; Retired = false }
                        events.[slot] <- gpuRecv input slot (endpointRecvEvent port.Request)
                        sourcesRefresh ready
                    | None -> ()
            | _ -> ()
            match state.PendingAttach with
            | Some port ->
                state.PendingAttach <- None
                let mutable slot = 0
                while slot < clientCount && not clients.[slot].Retired do slot <- slot + 1
                if slot < clientCount then
                    renderResetClient state.RenderSeam slot |> ignore
                    clients.[slot] <- { Port = port; Sender = 0; Retired = false }
                    events.[slot] <- gpuRecv input slot (endpointRecvEvent port.Request)
                    sourcesRefresh ready
                else
                    gpuCloseServerPort port
            | None -> ()
            if retired then sourcesRefresh ready
            state.MaxWorkUs <- max state.MaxWorkUs (int64 (nowUs () - started))
            if deadlinePassed state.NextReport then
                if max state.MaxInputUs (max state.MaxWorkUs state.MaxPresentUs) >= 33000L then
                    let sched = rtProcSchedSnapshot (selfPid ())
                    logEvent 3 301
                    putS (if parent.IsSome then "[NEST]" else "[GPU-P]")
                    putS " slow us input="; putd (int state.MaxInputUs)
                    putS " loop="; putd (int state.MaxWorkUs)
                    putS " present="; putd (int state.MaxPresentUs)
                    putS " max-ready="; putd (int (int64 sched.MaxReadyTicks / int64 (max 1 tscPerUs))); nl ()
                state.MaxInputUs <- 0L
                state.MaxWorkUs <- 0L
                state.MaxPresentUs <- 0L
                state.NextReport <- deadlineInMs 1000L<ms>
            // A perpetually ready input queue never enters syncUntil.
            procCheckpoint () |> ignore
        sourcesClose ready
        for i = 0 to clients.Length - 1 do
            if not clients.[i].Retired then
                vgpuRetireRenderClient state.RenderSeam i |> ignore
                gpuCliDropSurfaces state (i + 1)
                gpuCloseServerPort clients.[i].Port
        Option.iter (fun (layer: Shell.Layer) -> Shell.disposeDesktop layer) state.Layer
        pageFreeK surfaces
    else
        gpuCloseServerPorts ports
        Option.iter captureClosePorts capturePorts

let gpuProc capture ports inputs console renderer audio applicationDesktop uiFonts themeName =
    gpuRun capture ports inputs console renderer (Some audio) applicationDesktop None gpuFbWidth gpuFbHeight None uiFonts themeName None

// Control RPCs and asynchronous frames share an ordered reply lane.
type GpuClient = private { mutable Port: GpuPort; Frames: GpuFrames.Queue }

let gpuClientAvailable (client: GpuClient) = gpuPortAvailable client.Port
let gpuClientEvents (client: GpuClient) = endpointRecvEvent client.Port.Events

let gpuClose (client: GpuClient) =
    GpuFrames.discard client.Frames
    gpuClosePort client.Port
    client.Port <- gpuNoPort

let private gpuFrameResult client ok =
    if not ok then gpuClose client
    ok

let gpuServiceFrames client =
    gpuClientAvailable client && gpuFrameResult client (GpuFrames.pump client.Frames)

let gpuFramePending (client: GpuClient) = GpuFrames.pending client.Frames
let gpuFrameReplyReady (client: GpuClient) = EndpointReadable client.Port.Reply

// Out of band: neither an event record length nor an endpoint status.
let GPU_FRAME_RELEASED = -3
let gpuFrameEvents (client: GpuClient) =
    let ack = Wrap (GpuFrames.replies client.Frames, fun reply ->
        if gpuFrameResult client (GpuFrames.complete client.Frames reply) then GPU_FRAME_RELEASED else ENDPOINT_CLOSED)
    Choose (ack, gpuClientEvents client)

let gpuQueueFrame (client: GpuClient) sid serial buf stride x y w h =
    let m = GpuFrames.message sid serial buf stride x y w h
    m > 0 && gpuFrameResult client (GpuFrames.submit client.Frames m buf)

let gpuQueueLegacyPresent (client: GpuClient) sid buf stride =
    if gpuFramePending client then false
    else
        let m = msgAlloc 32
        if m <= 0 then false
        else
            msgWriteI32 m 0 GPU_SURF_PRESENT
            msgWriteI32 m 4 sid
            msgWriteI32 m 8 buf
            msgWriteI32 m 12 stride
            msgWriteI32 m 16 0
            gpuFrameResult client (GpuFrames.submit client.Frames m buf)

let gpuOpen (port: GpuPort) =
    let connection = { Port = port; Frames = GpuFrames.create port.Send port.Reply }
    if gpuPortAvailable port then
        if endpointTrySend port.Send 0 <> 1 || syncUntil (endpointRecvEvent port.Reply) (deadlineInMs 12000L<ms>) <> 3 then
            gpuClose connection
    connection

let private gpuEnqueue (client: GpuClient) msg buf =
    let port = client.Port
    let receiver = endpointReceiverForSend port.Send
    if receiver <= 0 then
        gpuClose client
        msgRelease msg
        false
    else
        let sent = endpointTrySendRecordBufTo port.Send receiver (msgPayloadK msg) (msgSize msg * 1<bytes>) buf
        if sent = ENDPOINT_CLOSED then gpuClose client
        msgRelease msg
        sent = 1

// Materialize only in the receiver's own message pool; an allocation miss
// discards the inline bytes without leaving the endpoint between records.
let gpuClientReadEvent (client: GpuClient) length =
    if length < 4 || length > 64 || length &&& 3 <> 0 then 0
    else
        let msg = msgAlloc length
        let target = if msg > 0 then msgPayloadK msg else kptrNull
        if endpointReadRecord client.Port.Events target (length * 1<bytes>) = 1 then msg
        else
            if msg > 0 then msgRelease msg
            0

let private gpuCallWithin budget (client: GpuClient) msg buf =
    let deadline = deadlineInMs budget
    if not (GpuFrames.finish client.Frames deadline) then
        msgRelease msg
        gpuClose client
        -1
    elif not (gpuEnqueue client msg buf) then -1
    else
        let reply = syncUntil (GpuFrames.replies client.Frames) deadline
        if reply < 0 then
            if reply = NOT_READY then putS "[GPU-C] call timeout\n"
            gpuClose client
            -1
        else reply - 2

let gpuCall client msg buf = gpuCallWithin 12000L<ms> client msg buf

// Creating the initial window is part of connecting. The GPU can still be
// rendering the console's boot backlog after acknowledging the open.
let gpuCreateWindow client msg = gpuCallWithin 12000L<ms> client msg 0


let gpuDestroyWindow client sid =
    let m = msgAlloc COMP_SURF_DESTROY_SIZE
    if m <= 0 then false
    else
        let mutable q = kStruct<CompSurfDestroy> (compMsgInit (msgPayloadK m) COMP_SURF_DESTROY_HDR)
        q.Sid <- sid
        q.Pad <- 0
        gpuCall client m 0 = 1

// Protocol probes need the actual rejection code, unlike app producers.
let gpuPresentFrame client sid serial buf stride grant =
    let m = GpuFrames.message sid serial buf stride 0 0 0 0
    if m <= 0 then -1 else gpuCall client m (if grant then buf else 0)

let gpuQueueDemoPresent client sid buf = gpuQueueLegacyPresent client sid buf 0

let gpuReq (client: GpuClient) op a b cc d =
    if not (gpuClientAvailable client) || (op = GPU_SURF_PRESENT && b = 0) then -1
    else
        let msg = msgAlloc 32
        if msg <= 0 then -1
        else
            msgWriteI32 msg 0 op
            msgWriteI32 msg 4 a
            msgWriteI32 msg 8 b
            msgWriteI32 msg 12 cc
            msgWriteI32 msg 16 d
            gpuCall client msg (if op = GPU_SURF_PRESENT then b else 0)

let gpuDrawSolids client buf clear (commands: Rbt.Renderer.Virgl.Solid[]) =
    let n = commands.Length
    let mutable size = 12
    if n > 0 && n <= 4 then
        for command in commands do
            size <- size + (match command with Rbt.Renderer.Virgl.Triangle _ | Rbt.Renderer.Virgl.Glyph _ -> 16 | _ -> 12)
    let msg = if size = 12 || size > 64 then 0 else msgAlloc size
    if msg <= 0 then false
    else
        msgWriteI32 msg 0 drawSolids
        msgWriteI32 msg 4 clear
        msgWriteI32 msg 8 buf
        let mutable valid = true
        let xy x y =
            if x < -32768 || x > 32767 || y < -32768 || y > 32767 then valid <- false
            (x &&& 65535) ||| (y <<< 16)
        let mutable offset = 12
        let write tag rgb a b =
            if rgb >>> 24 <> 0 then valid <- false
            msgWriteI32 msg offset (tag ||| rgb)
            msgWriteI32 msg (offset + 4) a
            msgWriteI32 msg (offset + 8) b
            offset <- offset + 12
        for command in commands do
            match command with
            | Rbt.Renderer.Virgl.FillRect (x0,y0,x1,y1,rgb) ->
                write 0 rgb (xy x0 y0) (xy x1 y1)
            | Rbt.Renderer.Virgl.Triangle (x0,y0,x1,y1,x2,y2,rgb) ->
                write 0x01000000 rgb (xy x0 y0) (xy x1 y1)
                msgWriteI32 msg offset (xy x2 y2)
                offset <- offset + 4
            | Rbt.Renderer.Virgl.SetClip (x0,y0,x1,y1) ->
                write 0x02000000 0 (xy x0 y0) (xy x1 y1)
            | Rbt.Renderer.Virgl.Image (x0,y0,x1,y1,w,h) ->
                if w < 1 || w > 160 || h < 1 || h > 120 then valid <- false
                write 0x03000000 ((h <<< 8) ||| w) (xy x0 y0) (xy x1 y1)
            | Rbt.Renderer.Virgl.Glyph (x0,y0,x1,y1,ascii,rgb) ->
                write 0x04000000 rgb (xy x0 y0) (xy x1 y1)
                msgWriteI32 msg offset ascii
                offset <- offset + 4
        if valid then gpuCallWithin 4000L<ms> client msg buf = 1
        else
            msgRelease msg
            false

let private copyParentBox (buf: int) (pixels: KPtr) (w: int) (x0: int) (y0: int) (x1: int) (y1: int) =
    let stride = w * 4
    let rowBytes = (x1 - x0) * 4
    if rowBytes > 0 && y1 > y0 then
        if bufIsContig buf = 1 then
            let dstBase = bufAddrPtr buf
            let off = (y0 * stride + x0 * 4) * 1<bytes>
            kCopyRows (kAdd dstBase off) (stride * 1<bytes>) (kAdd pixels off) (stride * 1<bytes>) (rowBytes * 1<bytes>) (y1 - y0)
        else
            for row = y0 to y1 - 1 do
                let mutable off = row * stride + x0 * 4
                let rowEnd = off + rowBytes
                while off < rowEnd do
                    let count = min (rowEnd - off) (bufSpan buf off)
                    kCopy (bufAtPtr buf off count) (kAdd pixels (off * 1<bytes>)) (count * 1<bytes>)
                    off <- off + count

// The active spare needs its own backlog plus the new pixels. The other
// spare is still read-only at the parent, so remember these changes there
// without touching its pixels. Either spare may be chosen after a rejection.
let private gpuParentRepair dirty useFirst =
    let a = kAdd dirty gpuRegionBytes
    let b = kAdd a gpuRegionBytes
    gpuRegionUnion a dirty
    gpuRegionUnion b dirty
    if useFirst then a else b

let private gpuEncodeDamage payload boxes =
    for i = 0 to gpuRegionCount boxes - 1 do
        let struct (x0, y0, x1, y1) = gpuRegionBox boxes i
        kWr32 payload ((16 + 8 * i) * 1<bytes>) (x0 ||| (y0 <<< 16))
        kWr32 payload ((20 + 8 * i) * 1<bytes>) (x1 ||| (y1 <<< 16))

let private gpuParentPresent (client: GpuClient) sid buf serial boxes =
    gpuRegionLimit boxes gpuNestedMaxBoxes
    let payload = kAdd boxes (4 * gpuRegionBytes)
    kWr32 payload 0<bytes> gpuNestedPresentOp
    kWr32 payload 4<bytes> sid
    kWr32 payload 8<bytes> buf
    kWr32 payload 12<bytes> serial
    gpuEncodeDamage payload boxes
    let tx = client.Port.Send
    let size = (16 + 8 * gpuRegionCount boxes) * 1<bytes>
    let rc = endpointTrySendRecordBufTo tx (endpointReceiverForSend tx) payload size buf
    if rc = 1 then None
    elif rc = ENDPOINT_CLOSED then Some (Always ENDPOINT_CLOSED)
    else Some (EndpointWritable(tx, 31)) // grant records need an empty 32-word request lane

let private gpuParentCreate client w h decorated =
    let m = msgAlloc COMP_SURF_CREATE_SIZE
    if m <= 0 then -1
    else
        let mutable q = kStruct<CompSurfCreate> (compMsgInit (msgPayloadK m) COMP_SURF_CREATE_HDR)
        q.W <- w
        q.H <- h
        q.Flags <- COMP_F_OPAQUE ||| COMP_F_HIDE_POINTER ||| (if decorated then COMP_F_DECORATED else 0)
        q.X <- 0
        q.Y <- 0
        q.Pad <- 0
        gpuCreateWindow client m

let private gpuHostedProc (outer: GpuPort) (ports: GpuServerPort[]) w h decorated shell uiFonts themeName overlay =
    bufCapStrict ()
    // Per-desktop backing and protected lanes only. Borrowed client frames
    // remain charged to their allocators, not the rest of the desktop tree.
    ipcLimitCurrent 24576 128 128
    let client = gpuOpen outer
    let sid =
        if w < gpuWindowMin || h < gpuWindowMin || w > gpuDesktopMaxW || h > gpuDesktopMaxH ||
           not (gpuClientAvailable client) || int64 outer.Events = 0L then -1
        else gpuParentCreate client w h decorated
    let mutable serial = -1
    let mutable focused = false
    let deadline = deadlineInMs 2000L<ms>
    let mutable waiting = sid >= 0
    let events = gpuClientEvents client
    while waiting && serial < 0 && not (deadlinePassed deadline) do
        let n = syncUntil events deadline
        let msg = gpuClientReadEvent client n
        if msg <= 0 then waiting <- false
        else
            let data = msgPayloadK msg
            if gpuTypedMsg data n COMP_EV_CONFIGURE_SIZE COMP_EV_CONFIGURE_HDR && kRd32 data 8<bytes> = sid then
                let q = kStruct<CompEvConfigure> data
                if q.W = w && q.H = h then
                    serial <- q.Serial
                    focused <- q.States &&& COMP_ST_FOCUSED <> 0
            elif gpuTypedMsg data n COMP_EV_CLOSE_SIZE COMP_EV_CLOSE_HDR then waiting <- false
            msgRelease msg
    if serial < 0 then gpuCloseServerPorts ports
    else
        let size = w * h * 4
        let scratch = bufAllocFrameTry size
        let pixels = if scratch <> 0 && bufIsContig scratch = 1 then bufAddrPtr scratch else kptrNull
        let first = if kIsNull pixels then 0 else bufAllocFrameTry size
        let second = if first = 0 then 0 else bufAllocFrameTry size
        if second <> 0 then
            let presentFn s dirty =
                let generation = bufGeneration ()
                let buf = if bufRefs first = 1 then first elif bufRefs second = 1 then second else 0
                if buf = 0 then Some (BuffersChanged generation)
                else
                    // Never send spare initialization/repair as visible damage.
                    let repair = gpuParentRepair dirty (buf = first)
                    for i = 0 to gpuRegionCount repair - 1 do
                        let struct (x0, y0, x1, y1) = gpuRegionBox repair i
                        copyParentBox buf pixels w x0 y0 x1 y1
                    gpuRegionClear repair
                    gpuParentPresent client sid buf s dirty
            let p =
                { Pixels = pixels; Events = outer.Events; Sid = sid; Serial = serial; Open = true
                  Dirty = kptrNull; Rejections = 0; Focused = focused
                  Reply = outer.Reply; InFlight = false; SentAt = 0L<us>
                  Blocked = Never; Present = presentFn }
            putS "[NEST] parent surface configured\n"
            gpuRun None ports [outer.Events] 0L<sendendpoint> None None true (Some p) w h shell uiFonts themeName overlay
        else gpuCloseServerPorts ports
        if first <> 0 then bufRelease first
        if second <> 0 then bufRelease second
        if scratch <> 0 then bufRelease scratch
    gpuClose client

let gpuNestedProc outer ports w h themeName = gpuHostedProc outer ports w h true None None themeName None

let gpuDesktopProc outer w h shell =
    gpuHostedProc outer (Array.create gpuSurfMax gpuNoServerPort) w h true (Some shell) None "" None

let gpuHostedDesktop outer w h decorated uiFonts themeName overlay =
    gpuHostedProc outer (Array.create gpuSurfMax gpuNoServerPort) w h decorated None uiFonts themeName (Some overlay)

// Console command "brightness [0-100]" (line = chars, len = count), for
// xhci.fs conExec: returns 1 when the line was this command.
let gpuConWordIs (line: int[]) (len: int) (w: string) =
    let n = int (strByteLen w)
    let mutable same = if len = n || (len > n && line.[n] = 32) then 1 else 0
    let mutable i = 0
    while same = 1 && i < n do
        if strByteAt w i <> line.[i] then same <- 0
        i <- i + 1
    same

let gpuConNumber (line: int[]) (len: int) (start: int) =
    let mutable v = 0
    let mutable digits = 0
    let mutable i = start
    while i < len do
        let c = line.[i]
        if c >= 48 && c <= 57 then
            v <- v * 10 + (c - 48)
            digits <- digits + 1
        i <- i + 1
    if digits = 0 then -1 else v

let gpuConBrightness (client: GpuClient) (line: int[]) (len: int) =
    if gpuConWordIs line len "brightness" = 0 then 0
    else
    let v = gpuConNumber line len 10
    let rc = gpuReq client GPU_SET_BRIGHTNESS v 0 0 0
    if v >= 0 && rc = 1 then
        putS "[CON] brightness set to "
        putd (gpuClamp v 0 100)
        putS "%\n"
    elif v < 0 && rc >= 0 then
        putS "[CON] brightness "
        putd rc
        putS "% (brightness 0-100 to change)\n"
    else putS "[CON] no backlight on this display\n"
    1
