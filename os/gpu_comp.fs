[<AutoOpen>]
module GpuComp

module Panel = Composit.Shell.PanelCore
module Scene = Composit.ScenePolicy

// ============================================================================
// Compositor (track J). A present shares one explicit buffer reference with
// the provider; the client still owns its own reference. The GPU proc composes every
// surface, back to front, over the desktop colour
// into the draw buffer and presents the damaged box (a flip on Intel).  It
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
let private gpuTitleH = 22
let private gpuFrame = 4
let private gpuGrip = 12
let private gpuCloseHit = 19
let private gpuMaximizeHit = 36
let private gpuDesktopBarH = 28
let private gpuDesktopMaxW = 1600
let private gpuDesktopMaxH = 900
let private gpuDesktopStartX = 96
let private gpuDesktopStartY = 96
let private gpuDesktopWideStartW = 800
let private gpuDesktopWideOffset = 1040 - 544
let private gpuCursorSize = 9
let private gpuWindowMin = 64
// GT fence test for fenced presents: J3's gpuFenceDone (gpu_bo.fs, a
// lock-free read of the timeline breadcrumb).  GT work itself goes by
// message to gtReqRing.
let gpuFenceSignaled (f: int) = gpuFenceDone f
// Output service (J2: hotplug detect/report, a library run in this proc):
// the GPU proc loop runs gpuOutServiceMaybe at least every gpuOutPeriodUs.
// J2's code is called directly from here (no hooks): mdHpdService
// (intel_hpd.fs) is a no-op unless the Intel hotplug service is on.
let gpuOutPeriodUs = 20000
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

let gpuMoveServerPort (port: GpuServerPort) identity =
    if int64 port.Request = 0L then port
    else
        { Request = endpointMoveRecv port.Request identity false
          Response = endpointMoveSend port.Response identity false
          Output = if int64 port.Output = 0L then port.Output else endpointMoveSend port.Output identity false
          Brightness = port.Brightness; Render = port.Render; Demo = port.Demo; AppTitle = port.AppTitle; X = port.X; Y = port.Y }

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
    { mutable Panel: Composit.Shell.PanelCore.State
      Current: unit -> Composit.Shell.PanelCore.State
      Launch: int -> GpuServerPort option
      mutable Pending: int }

type private ParentSurface =
    { Pixels: KPtr
      Events: RecvEndpoint
      Sid: int
      mutable Serial: int
      mutable Dirty: bool
      mutable Open: bool
      mutable Focused: bool
      Present: int -> bool }

type private GpuSurfaceState = {
    Surfaces: KPtr
    Clients: GpuServerClient[]
    Renderer: GtSurfacePort option
    Parent: ParentSurface option
    mutable Width: int
    mutable Height: int
    ApplicationDesktop: bool
    Shell: DesktopShell option
    mutable DesktopWideFirst: bool
    mutable RenderFailed: bool
    mutable Redraw: bool
    mutable FocusSid: int
    mutable PointerX: int
    mutable PointerY: int
    mutable PointerOn: bool
    mutable PointerHidden: bool
    mutable NextSerial: int
    Stack: Scene.Stack<int>
    mutable Composes: int
    mutable OutputTick: int64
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
    mutable ConStore: KPtr
    mutable ConSid: int
    ConsoleOutput: SendEndpoint
}

let private gpuSurfaceState surfaces clients console renderer applicationDesktop parent width height shell =
    { Surfaces = surfaces
      Clients = clients
      Renderer = renderer
      Parent = parent
      Width = width
      Height = height
      ApplicationDesktop = applicationDesktop
      Shell = shell
      DesktopWideFirst = false
      RenderFailed = false
      Redraw = false
      FocusSid = -1
      PointerX = 0
      PointerY = 0
      PointerOn = false
      PointerHidden = false
      NextSerial = 0
      Stack = Scene.createStack gpuSurfMax
      Composes = 0
      OutputTick = 0L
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
      ConStore = kptrNull
      ConSid = -1
      ConsoleOutput = console }

let private gpuOutServiceMaybe (state: GpuSurfaceState) audio =
    let now = int64 (cycles ())
    if now - state.OutputTick < int64 gpuOutPeriodUs * int64 tscPerUs then false
    else
        state.OutputTick <- now
        if gpuBackend = 2 && mdCoreUp = 1 then mdHpdService audio
        elif gpuBackend = 6 then intelScanoutService ()
        true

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
    if not state.RenderFailed then
        match state.Parent with
        | None -> state.RenderFailed <- not (gpuComposeFill state.Renderer x y w h color)
        | Some parent ->
            for row = y to y + h - 1 do
                gpuFillSpanK (kAdd parent.Pixels ((row * state.Width + x) * 4<bytes>)) w color
            parent.Dirty <- true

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

let private gpuTextClipped (state: GpuSurfaceState) bx0 by0 bx1 by1 x y endX text color =
    let struct (fb, pitch) =
        match state.Parent with
        | Some p -> struct (p.Pixels, state.Width * 4)
        | None -> struct (gpuFbK (), gpuFbStride)
    gpuDrawInk fb pitch bx0 by0 bx1 by1 x y endX text color

let private gpuDesktopBackground (state: GpuSurfaceState) x0 y0 x1 y1 =
    gpuSurfaceFill state x0 y0 (x1 - x0) (y1 - y0) gpuSurfBg
    if state.ApplicationDesktop && state.Shell.IsNone then
        let top = gpuMax 0 (state.Height - gpuDesktopBarH)
        gpuFillClipped state x0 y0 x1 y1 0 top state.Width gpuDesktopBarH 0x202A38
        gpuFillClipped state x0 y0 x1 y1 0 top state.Width 1 0x43546B
        if not state.RenderFailed then
            gpuTextClipped state x0 y0 x1 y1 12 (top + 6) x1 "rbt-os Desktop" 0xE2EAF5
            let hint = "Drag title bar to move   |   Drag edges to resize"
            let left = state.Width - 12 - int (strByteLen hint) * fontW
            if left >= 120 then gpuTextClipped state x0 y0 x1 y1 left (top + 6) x1 hint 0xB3C1D3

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
        row <- row + 1
    match state.Parent with
    | Some p -> p.Dirty <- true
    | None -> gpuDirtyUnion ix0 iy0 ix1 iy1

let private gpuSurfBlitBox (state: GpuSurfaceState) s bx0 by0 bx1 by1 =
    let x = gpuSurfGet state s 2
    let y = gpuSurfGet state s 3
    let w = gpuSurfGet state s 4
    let h = gpuSurfGet state s 5
    if gpuDecorated state s then
        let title = if s = state.FocusSid then 0x335E93 else 0x424955
        gpuFillClipped state bx0 by0 bx1 by1 (x - gpuFrame) (y - gpuTitleH) (w + 2 * gpuFrame) gpuTitleH title
        gpuFillClipped state bx0 by0 bx1 by1 (x - gpuFrame) y gpuFrame h title
        gpuFillClipped state bx0 by0 bx1 by1 (x + w) y gpuFrame h title
        gpuFillClipped state bx0 by0 bx1 by1 (x - gpuFrame) (y + h) (w + 2 * gpuFrame) gpuFrame title
        let right = x + w
        if state.ApplicationDesktop then
            gpuFillClipped state bx0 by0 bx1 by1 (right - gpuCloseHit) (y - 19) (gpuCloseHit + gpuFrame) 16 0x703333
            gpuFillClipped state bx0 by0 bx1 by1 (right - gpuMaximizeHit) (y - 19) (gpuMaximizeHit - gpuCloseHit) 16 0x26384C
            if not state.RenderFailed && by0 < y && by1 > y - 19 then
                let owner = gpuSurfGet state s 7
                if owner > 0 then
                    gpuTextClipped state bx0 by0 bx1 by1 (x + 5) (y - 19) (right - gpuMaximizeHit - 4)
                        state.Clients.[owner - 1].Port.AppTitle 0xF3F5F8
                gpuTextClipped state bx0 by0 bx1 by1 (right - 4) (y - 19) (right + gpuFrame) "X" 0xFFFFFF
            if gpuSurfGet state s gpuSurfFull = gpuSurfMaximized then
                gpuFillClipped state bx0 by0 bx1 by1 (right - 30) (y - 18) 10 1 0xF3F5F8
                gpuFillClipped state bx0 by0 bx1 by1 (right - 21) (y - 18) 1 9 0xF3F5F8
            gpuFillClipped state bx0 by0 bx1 by1 (right - 32) (y - 16) 1 10 0xF3F5F8
            gpuFillClipped state bx0 by0 bx1 by1 (right - 23) (y - 16) 1 10 0xF3F5F8
        // Keep the close chip and frame geometry stable for scanout readers.
        gpuFillClipped state bx0 by0 bx1 by1 (right - 15) (y - 16) 10 10 0xBD5757
        gpuFillClipped state bx0 by0 bx1 by1 (right - 32) (y - 16) 10 2 0xF3F5F8
        gpuFillClipped state bx0 by0 bx1 by1 (right - 32) (y - 8) 10 2 0xF3F5F8
        if gpuWindowResizable state s then
            gpuFillClipped state bx0 by0 bx1 by1 (right - gpuGrip) (y + h) (gpuGrip + gpuFrame) gpuFrame 0x94A9C1
            if state.ApplicationDesktop then
                gpuFillClipped state bx0 by0 bx1 by1 right (y + h - gpuGrip) gpuFrame gpuGrip 0x94A9C1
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
    if not state.RenderFailed && ix1 > ix0 && iy1 > iy0 then
        let stride = gpuSurfGet state s 6
        match state.Renderer with
        | Some _ when b <> 0 ->
            state.RenderFailed <- not (gpuComposeCopy state.Renderer b (stride * 1<bytes>) (ix0 - x) (iy0 - y) ix0 iy0 (ix1 - ix0) (iy1 - iy0))
        | _ ->
            if b <> 0 && (state.Parent.IsSome || bufChunks b > 1) then gpuBlitScatter state b stride x y ix0 iy0 ix1 iy1
            else
                let pix = if b = 0 then raw else bufAddrK (bufH b)
                let _ = gpuBlitK pix (ix0 - x) (iy0 - y) ix0 iy0 (ix1 - ix0) (iy1 - iy0) stride
                ()

let private gpuSurfOverlayBox (state: GpuSurfaceState) cx0 cy0 cx1 cy1 =
    for i = state.Stack.Count - 1 downto 0 do
        if not state.RenderFailed then gpuSurfBlitBox state state.Stack.Items.[i] cx0 cy0 cx1 cy1
    match state.Shell with
    | Some shell when cy0 < Panel.fullHeight || (cx0 < Panel.menuWidth && Panel.isOpen shell.Panel) ->
        let owner = if state.FocusSid < 0 then 0 else gpuSurfGet state state.FocusSid 7
        let active = if owner > 0 then state.Clients.[owner - 1].Port.AppTitle else ""
        Composit.Shell.PanelCore.paint shell.Panel state.Width active
            (gpuFillClipped state cx0 cy0 cx1 cy1)
            (fun x y color text -> gpuTextClipped state cx0 cy0 cx1 cy1 x y cx1 text color)
    | _ -> ()
    if state.PointerOn && not state.PointerHidden then
        let x = state.PointerX
        let y = state.PointerY
        gpuFillClipped state cx0 cy0 cx1 cy1 x y 3 gpuCursorSize 0x101014
        gpuFillClipped state cx0 cy0 cx1 cy1 x y gpuCursorSize 3 0x101014
        gpuFillClipped state cx0 cy0 cx1 cy1 (x + 1) (y + 1) 1 (gpuCursorSize - 2) 0xFFFFFF
        gpuFillClipped state cx0 cy0 cx1 cy1 (x + 1) (y + 1) (gpuCursorSize - 2) 1 0xFFFFFF
    state.Composes <- state.Composes + 1

// Recompose a screen box: desktop colour, then every surface back to front.
let private gpuSurfComposeBox (state: GpuSurfaceState) (x0: int) (y0: int) (x1: int) (y1: int) =
    let cx0 = gpuClamp x0 0 state.Width
    let cy0 = gpuClamp y0 0 state.Height
    let cx1 = gpuClamp x1 0 state.Width
    let cy1 = gpuClamp y1 0 state.Height
    if not state.Redraw && not state.RenderFailed && cx1 > cx0 && cy1 > cy0 then
        gpuDesktopBackground state cx0 cy0 cx1 cy1
        gpuSurfOverlayBox state cx0 cy0 cx1 cy1

let private gpuSurfComposeFrame (state: GpuSurfaceState) decorated x y w h =
    let frame = if decorated then gpuFrame else 0
    let title = if decorated then gpuTitleH else 0
    gpuSurfComposeBox state (x - frame) (y - title) (x + w + frame) (y + h + frame)

let private gpuSurfComposeSlot (state: GpuSurfaceState) (s: int) =
    gpuSurfComposeFrame state (gpuDecorated state s) (gpuSurfGet state s 2) (gpuSurfGet state s 3) (gpuSurfGet state s 4) (gpuSurfGet state s 5)

let private gpuSurfFlushDirty (state: GpuSurfaceState) =
    if state.Redraw && not state.RenderFailed then
        state.Redraw <- false
        gpuSurfComposeBox state 0 0 state.Width state.Height
    if state.RenderFailed then
        // Keep the last scanout until the retained surfaces can be redrawn.
        state.RenderFailed <- false
        state.Redraw <- true
    elif state.Parent.IsSome then
        match state.Parent with
        | Some p when p.Dirty && p.Open -> p.Dirty <- not (p.Present p.Serial)
        | _ -> ()
    elif gpuDirtyAny = 1 then
        let x = gpuDirtyX0
        let y = gpuDirtyY0
        let presented = gpuComposeFlush state.Renderer x y (gpuDirtyX1 - x) (gpuDirtyY1 - y)
        if state.Renderer.IsSome && presented <> 1 then state.Redraw <- true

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
        Scene.raiseWindow id state.Stack sid
        sid
    else -1

let private gpuSurfCancelPending (state: GpuSurfaceState) sid =
    let b = gpuSurfGet state sid 9
    gpuSurfSet state sid 9 0
    gpuSurfRelease state b

// Full damage is needed for the first frame at a new size, or after an
// intermediate asynchronous frame was skipped. Otherwise compose only damage.
let private gpuSurfShow (state: GpuSurfaceState) sid buf stride dx dy dw dh =
    let old = gpuSurfGet state sid 1
    let full = old = 0 || dw = 0 || gpuSurfGet state sid gpuSurfAwaitFrame = 1
    gpuSurfSet state sid gpuSurfAwaitFrame 0
    gpuSurfSet state sid 1 buf
    gpuSurfSet state sid 6 stride
    let w = gpuSurfGet state sid 4
    let h = gpuSurfGet state sid 5
    if not (gpuFixedProjection state sid) then
        gpuSurfSet state sid gpuSurfBufW w
        gpuSurfSet state sid gpuSurfBufH h
    if full then gpuSurfComposeSlot state sid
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
    if fence <> 0 && gpuFenceSignaled fence = 0 then
        gpuSurfSet state sid 9 buf
        gpuSurfSet state sid 10 fence
        gpuSurfSet state sid 11 stride
        gpuSurfSet state sid gpuSurfDamageX dx
        gpuSurfSet state sid gpuSurfDamageY dy
        gpuSurfSet state sid gpuSurfDamageW dw
        gpuSurfSet state sid gpuSurfDamageH dh
        kWrDeadline state.Surfaces (gpuSurfOff sid gpuSurfFenceDeadline) (deadlineInMs 250L<ms>)
    else gpuSurfShow state sid buf stride dx dy dw dh

let private gpuSurfPromote (state: GpuSurfaceState) () =
    let mutable s = 0
    while s < gpuSurfMax do
        let pend = gpuSurfGet state s 9
        if pend <> 0 then
            if gpuFenceSignaled (gpuSurfGet state s 10) = 1 then
                gpuSurfSet state s 9 0
                gpuSurfShow state s pend (gpuSurfGet state s 11) (gpuSurfGet state s gpuSurfDamageX) (gpuSurfGet state s gpuSurfDamageY)
                    (gpuSurfGet state s gpuSurfDamageW) (gpuSurfGet state s gpuSurfDamageH)
            elif deadlinePassed (kRdDeadline state.Surfaces (gpuSurfOff s gpuSurfFenceDeadline)) then
                gpuSurfCancelPending state s
                gpuSurfSet state s gpuSurfAwaitFrame 1
        s <- s + 1

let private gpuSurfFits (state: GpuSurfaceState) buf stride w h =
    buf <> 0 && stride >= w * 4 && (stride &&& 3) = 0 && stride <= bufCap buf / h &&
    (state.Renderer.IsNone || (stride <= 65535 && h <= 32767))

let private gpuSurfPresent (state: GpuSurfaceState) (owner: int) (sid: int) (buf: int) (stride0: int) (fence: int) =
    if gpuSurfMine state sid owner = 0 || (state.Parent.IsSome && fence <> 0) then
        gpuSurfRelease state buf
        0
    else
        let w = gpuSurfGet state sid 4
        let h = gpuSurfGet state sid 5
        let stride = if stride0 > 0 then stride0 else w * 4
        if not (gpuSurfFits state buf stride w h) then
            gpuSurfRelease state buf
            0
        else
            gpuSurfSubmit state sid buf stride fence 0 0 0 0
            1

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
    gpuSurfCancelPending state sid
    let old = gpuSurfGet state sid 1
    Scene.removeWindow id state.Stack sid
    gpuSurfSet state sid 0 0
    gpuSurfSet state sid 1 0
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

let private gpuTakePresent donor (payload: KPtr) =
    let buf = kRd32 payload 8<bytes>
    if bufTakeFrom buf donor = 1 then buf else 0

let private gpuTakeTypedBuf donor (wire: int64) =
    let buf = int wire
    if wire = int64 buf && bufTakeFrom buf donor = 1 then buf else 0

let private gpuTypedMsg payload length size hdr =
    length = size && compMsgOk payload hdr = 1

let private gpuDiscardReq (state: GpuSurfaceState) donor length payload =
    if gpuTypedMsg payload length COMP_SURF_PRESENT_SIZE COMP_SURF_PRESENT_HDR then
        let q = kStruct<CompSurfPresent> payload
        gpuSurfRelease state (gpuTakeTypedBuf donor q.Buf)
    elif length >= 12 && (kRd32 payload 0<bytes> = GPU_SURF_PRESENT || kRd32 payload 0<bytes> = drawSolids) then
        gpuSurfRelease state (gpuTakePresent donor payload)

// Clear RGB and output grant, then tag/RGB and two signed XY pairs
// (three for triangles). A clip, triangle and two fills fit in 64 bytes.
let private gpuRenderBatch buf payload length =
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
        vgpuRenderSolids buf clear commands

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

let private gpuEventFocus (state: GpuSurfaceState) sid focused =
    let ring = gpuEventRing state sid
    let msg = gpuEventAlloc ring COMP_EV_FOCUS_SIZE true
    if msg = 0 then false
    else
        let mutable e = kStruct<CompEvFocus> (compMsgInit (msgPayloadK msg) COMP_EV_FOCUS_HDR)
        e.Sid <- gpuSurfToken state sid
        e.In <- focused
        e.Tsc <- int64 (cycles ())
        gpuEventSend ring msg

let private gpuEventConfigure (state: GpuSurfaceState) sid =
    let ring = gpuEventRing state sid
    let msg = gpuEventAlloc ring COMP_EV_CONFIGURE_SIZE true
    if msg = 0 then false
    else
        let mutable e = kStruct<CompEvConfigure> (compMsgInit (msgPayloadK msg) COMP_EV_CONFIGURE_HDR)
        let struct (w, h) = gpuBufferSize state sid
        e.Sid <- gpuSurfToken state sid
        e.W <- w
        e.H <- h
        e.Serial <- gpuSurfGet state sid gpuSurfSerial
        e.States <- (if sid = state.FocusSid then COMP_ST_FOCUSED else 0) |||
                    (if gpuSurfGet state sid gpuSurfFull <> 0 then COMP_ST_MAXIMIZED else 0)
        e.Pad <- 0
        e.Tsc <- int64 (cycles ())
        gpuEventSend ring msg

let private gpuEventClose (state: GpuSurfaceState) sid =
    let ring = gpuEventRing state sid
    let msg = gpuEventAlloc ring COMP_EV_CLOSE_SIZE true
    if msg = 0 then false
    else
        let mutable e = kStruct<CompEvClose> (compMsgInit (msgPayloadK msg) COMP_EV_CLOSE_HDR)
        e.Sid <- gpuSurfToken state sid
        e.Pad <- 0
        e.Tsc <- int64 (cycles ())
        gpuEventSend ring msg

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

let private gpuEventControls (state: GpuSurfaceState) () =
    let mutable s = 0
    while s < gpuSurfMax do
        if gpuSurfGet state s 0 = 1 && gpuSurfGet state s gpuSurfWindow = 1 then gpuEventControl state s
        s <- s + 1

let private gpuWindowFocus (state: GpuSurfaceState) sid =
    let old = state.FocusSid
    if sid <> old then
        state.FocusSid <- sid
        if state.Shell.IsSome then gpuSurfComposeBox state 0 0 state.Width Panel.fullHeight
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
        if sid >= 0 then
            Scene.raiseWindow id state.Stack sid
            gpuSurfSet state sid gpuSurfFocusPending (gpuSurfGet state sid gpuSurfFocusPending ||| 2)
            gpuEventControl state sid
            gpuSurfComposeSlot state sid

let private shellCaptures (state: GpuSurfaceState) y =
    match state.Shell with
    | Some shell -> y < Panel.fullHeight || Panel.isOpen shell.Panel
    | None -> false

let private gpuWindowHit (state: GpuSurfaceState) px py =
    let mutable rank = 0
    let mutable hit = -1
    while hit < 0 && rank < state.Stack.Count do
        let s = state.Stack.Items.[rank]
        let x = gpuSurfGet state s 2
        let y = gpuSurfGet state s 3
        let decorated = gpuDecorated state s
        let frame = if decorated then gpuFrame else 0
        let title = if decorated then gpuTitleH else 0
        if Composit.ScenePolicy.contains (x - frame) (y - title)
               (gpuSurfGet state s 4 + 2 * frame) (gpuSurfGet state s 5 + title + frame) px py then hit <- s
        rank <- rank + 1
    if hit >= 0 && not (shellCaptures state py) && gpuSurfGet state hit gpuSurfWindow = 1 then hit else -1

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
            gpuSurfComposeBox state state.PointerX state.PointerY (state.PointerX + gpuCursorSize) (state.PointerY + gpuCursorSize)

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
        let top = if state.Shell.IsSome then Panel.fullHeight + gpuTitleH else gpuTitleH
        struct (gpuFrame, top, state.Width - 2 * gpuFrame, state.Height - top - gpuFrame)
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
        let frame = if gpuDecorated state sid then gpuFrame else 0
        let title = if gpuDecorated state sid then gpuTitleH else 0
        let oldFrame = if decorated then gpuFrame else 0
        let oldTitle = if decorated then gpuTitleH else 0
        gpuSurfComposeBox state (gpuMin (ox - oldFrame) (x - frame)) (gpuMin (oy - oldTitle) (y - title))
            (gpuMax (ox + ow + oldFrame) (x + w + frame)) (gpuMax (oy + oh + oldFrame) (y + h + frame))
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

let private gpuWindowDrop (state: GpuSurfaceState) sid =
    if state.FocusSid = sid then
        let next =
            if state.ApplicationDesktop then
                Scene.replacementFocus id state.Stack sid (fun s ->
                    gpuSurfGet state s gpuSurfWindow = 1 && (gpuSurfGet state s gpuSurfFlags &&& COMP_F_NO_FOCUS) = 0)
                |> Option.defaultValue -1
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

let private gpuEventPointer (state: GpuSurfaceState) sid stamp =
    let ring = gpuEventRing state sid
    let msg = gpuEventAlloc ring COMP_EV_POINTER_SIZE false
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
    let msg = gpuEventAlloc ring COMP_EV_BUTTON_SIZE false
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
    elif state.FocusSid < 0 then
        if not state.ApplicationDesktop && usage <= 0xFF then
            state.ConsoleMods <-
                if value = 0 then state.ConsoleMods &&& (~~~modifier) else state.ConsoleMods ||| modifier
            inputSendAt state.ConsoleOutput header value (stamp * 1L<tsc>)
    else
        let sid = state.FocusSid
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

let private gpuPointerDeliver (state: GpuSurfaceState) stamp =
    let sid = if state.GrabSid >= 0 then state.GrabSid else gpuWindowHit state state.PointerX state.PointerY
    if sid >= 0 && sid = state.FocusSid && gpuSurfGet state sid gpuSurfFocusPending = 0 &&
       (state.GrabSid >= 0 || gpuWindowContent state sid) && gpuPointerReady state sid then gpuEventPointer state sid stamp

let private gpuPointerPending (source: GpuInputSource) =
    source.Dx <> 0 || source.Dy <> 0 || source.AbsX >= 0 || source.AbsY >= 0

let private gpuPointerCoordinate limit previous relative absolute =
    if absolute < 0 then gpuClamp (previous + relative) 0 (limit - 1)
    else int ((int64 absolute * int64 (limit - 1) + 16383L) / 32767L)

let private gpuPointerApply (state: GpuSurfaceState) (source: GpuInputSource) stamp =
    if gpuPointerPending source || not state.PointerOn then
        let ox = state.PointerX
        let oy = state.PointerY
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
        if redrawOld then gpuSurfComposeBox state ox oy (ox + gpuCursorSize) (oy + gpuCursorSize)
        if not state.PointerHidden then
            gpuSurfComposeBox state state.PointerX state.PointerY (state.PointerX + gpuCursorSize) (state.PointerY + gpuCursorSize)
        if s < 0 then gpuPointerDeliver state stamp

let private panelAction (state: GpuSurfaceState) shell action =
    if action >= 0 then shell.Pending <- action
    state.Redraw <- true
    gpuCursorRefresh state ()

let private gpuWindowButton (state: GpuSurfaceState) button down stamp =
    if state.GrabSid < 0 && state.DragSid < 0 && shellCaptures state state.PointerY then
        match state.Shell with
        | Some shell when button = 0 && down = 1 ->
            panelAction state shell (Composit.Shell.PanelCore.click shell.Panel state.PointerX state.PointerY)
        | _ -> ()
    elif button >= 0 && button < 5 then
        let mask = 1 <<< button
        let sid = if state.GrabSid >= 0 then state.GrabSid else gpuWindowHit state state.PointerX state.PointerY
        if button = 0 && down = 0 && state.DragSid >= 0 then
            let s = state.DragSid
            let resized = state.DragEdges <> 0u
            state.DragSid <- -1
            if resized && gpuSurfGet state s gpuSurfConfigPending = 1 then
                gpuViewport state s
                gpuEventControl state s
        elif state.DragSid < 0 then
            let mutable decoration = false
            if down = 1 && button = 0 && state.GrabSid < 0 then
                if sid < 0 then gpuWindowFocus state -1
                elif (gpuSurfGet state sid gpuSurfFlags &&& COMP_F_NO_FOCUS) = 0 then
                    gpuWindowFocus state sid
                    if gpuDecorated state sid && not (gpuWindowContent state sid) then
                        decoration <- true
                        let x = gpuSurfGet state sid 2
                        let y = gpuSurfGet state sid 3
                        let w = gpuSurfGet state sid 4
                        let h = gpuSurfGet state sid 5
                        let px = state.PointerX
                        let py = state.PointerY
                        // Keep the existing extended bottom-right grip. The top
                        // three rows sit above both title buttons.
                        let resize = gpuWindowResizable state sid
                        let title = py < y && (not resize || py >= y - gpuTitleH + 3)
                        let grip = (py >= y + h && px >= x + w - gpuGrip) ||
                                   (state.ApplicationDesktop && px >= x + w && py >= y + h - gpuGrip)
                        match Composit.ScenePolicy.decoration
                                  (title && px >= x + w - gpuCloseHit)
                                  (title && px >= x + w - gpuMaximizeHit) false title resize
                                  (px < x) (grip || px >= x + w) (py < y) (grip || py >= y + h) with
                        | Composit.ScenePolicy.Resize edges ->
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
                        | _ -> ()
            if not decoration && sid >= 0 && sid = state.FocusSid && state.DragSid < 0 &&
               gpuSurfGet state sid gpuSurfFocusPending = 0 &&
               (state.GrabSid >= 0 || gpuWindowContent state sid) &&
               (down = 1 || (state.Buttons &&& mask) <> 0) then
                if gpuPointerReady state sid then
                    state.Buttons <- if down = 1 then state.Buttons ||| mask else state.Buttons &&& (~~~mask)
                    state.GrabSid <- if state.Buttons <> 0 then sid else -1
                    gpuEventPointer state sid stamp
                    if not (gpuEventButton state sid button down stamp) then gpuWindowFocus state -1
                elif down = 0 then gpuWindowFocus state -1
        gpuCursorRefresh state ()

let private gpuDesktopInput (state: GpuSurfaceState) (source: GpuInputSource) header value stamp =
    let kind = inputKind header
    let code = inputCode header
    if kind = INPUT_REL && code = 0 then source.Dx <- source.Dx + value
    elif kind = INPUT_REL && code = 1 then source.Dy <- source.Dy + value
    elif kind = INPUT_ABS && code = ABS_X then source.AbsX <- gpuClamp value 0 32767
    elif kind = INPUT_ABS && code = ABS_Y then source.AbsY <- gpuClamp value 0 32767
    elif kind <> INPUT_SYN || gpuPointerPending source then
        if kind = INPUT_KEY then
            gpuWindowKey state source header code value stamp
            gpuCursorRefresh state ()
        elif kind = INPUT_SYN then gpuPointerApply state source stamp
        elif kind = INPUT_BTN then
            gpuPointerApply state source stamp
            gpuWindowButton state code (if value = 0 then 0 else 1) stamp
        elif kind = INPUT_REL && (code = 6 || code = 8) then
            gpuPointerApply state source stamp
            let s = if state.GrabSid >= 0 then state.GrabSid else gpuWindowHit state state.PointerX state.PointerY
            if s >= 0 && s = state.FocusSid && (state.GrabSid >= 0 || gpuWindowContent state s) &&
               gpuSurfGet state s gpuSurfFocusPending = 0 && gpuPointerReady state s then
                // Compositor Wheel counts toward the viewer; native REL_WHEEL
                // uses evdev direction, as does the guest after conversion.
                gpuEventAxis state s (if code = 8 then -value else 0) (if code = 6 then value else 0) stamp
        gpuSurfFlushDirty state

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

let private gpuNextEvent (events: Event[]) wait first =
    let count = events.Length
    let mutable msg = NOT_READY
    let mutable i = 0
    while msg = NOT_READY && i < count do
        msg <- trySync events.[(first + i) % count]
        i <- i + 1
    if msg = NOT_READY then
        syncUntil wait (deadlineInUs (int64 gpuOutPeriodUs * 1L<us>))
    else msg

let private gpuSingleSurface (state: GpuSurfaceState) owner =
    let mutable i = 0
    while i < gpuSurfMax && gpuSurfMine state i owner = 0 do i <- i + 1
    i = gpuSurfMax

let private gpuLegacyRequest (state: GpuSurfaceState) (port: GpuServerPort) donor owner length (payload: KPtr) =
    let op = kRd32 payload 0<bytes>
    if op = GPU_SURF_CREATE && length >= 20 then
        if gpuSingleSurface state owner then
            let sid = gpuSurfCreate state owner (kRd32 payload 4<bytes> + port.X) (kRd32 payload 8<bytes> + port.Y) (kRd32 payload 12<bytes>) (kRd32 payload 16<bytes>)
            gpuSurfToken state sid
        else -1
    elif op = GPU_SURF_PRESENT && length >= 20 then
        let sid = gpuSurfResolve state owner (kRd32 payload 4<bytes>) 0
        gpuSurfPresent state owner sid (gpuTakePresent donor payload) (kRd32 payload 12<bytes>) (kRd32 payload 16<bytes>)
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
        putd (logRingPos - gpuLogTail)
        putS " drops="
        putd gpuLogDrops
        nl ()
        1
    else 0

let private gpuDamageFits w h x y dw dh =
    (x = 0 && y = 0 && dw = 0 && dh = 0) ||
    (x >= 0 && y >= 0 && dw > 0 && dh > 0 && dw <= w - x && dh <= h - y)

let private gpuTypedPresent (state: GpuSurfaceState) donor owner (payload: KPtr) =
    let q = kStruct<CompSurfPresent> payload
    let buf = gpuTakeTypedBuf donor q.Buf
    let sid = gpuSurfResolve state owner q.Sid 1
    let fence = int q.Fence
    let result =
        if sid < 0 || buf = 0 || q.Fmt <> COMP_FMT_XRGB8888 || q.Fence <> int64 fence ||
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
                if not (gpuDamageFits w h x y dw dh) || not (gpuSurfFits state buf stride w h) then 0
                else
                    gpuSurfSubmit state sid buf stride fence x y dw dh
                    1
            elif q.Serial >= 0 && q.Serial < serial &&
                 gpuDesktopNegotiatesSize state (gpuSurfGet state sid gpuSurfFlags) &&
                 stride > 0 && (stride &&& 3) = 0 && (state.Renderer.IsNone || stride <= 65535) then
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
        if endpointReceiverForSend port.Output = donor && gpuSingleSurface state owner then
            let flags = q.Flags
            let w = q.W
            let h = q.H
            // A launcher supplies an absolute origin. Legacy boot lanes
            // offset the position requested by the client instead.
            let x, y =
                if state.Shell.IsSome then port.X, port.Y
                else q.X + port.X, q.Y + port.Y
            let x =
                if state.Shell.IsNone && state.ApplicationDesktop && state.DesktopWideFirst && port.X > 0 &&
                   gpuDesktopCompact flags w h then x + gpuDesktopWideOffset
                else x
            let sid = gpuWindowCreate state owner flags x y w h
            if sid >= 0 && state.Shell.IsNone && state.ApplicationDesktop && port.X = 0 && (flags &&& COMP_F_DECORATED) <> 0 then
                state.DesktopWideFirst <- w >= gpuDesktopWideStartW
                if state.DesktopWideFirst then
                    gpuPlaceDesktopSibling state
                    gpuSurfFlushDirty state
            gpuSurfToken state sid
        else -1
    elif gpuTypedMsg payload length COMP_SURF_PRESENT_SIZE COMP_SURF_PRESENT_HDR then gpuTypedPresent state donor owner payload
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
    else 0

let private gpuServe (state: GpuSurfaceState) owner length =
    let client = state.Clients.[owner - 1]
    let port = client.Port
    if length = ENDPOINT_CLOSED then
        client.Retired <- true
        gpuCliDropSurfaces state owner
        gpuCloseServerPort port
        if client.Sender > 0 then
            if port.Demo then state.Reaped <- state.Reaped + 1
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
            gpuCliDropSurfaces state owner
            gpuCloseServerPort port
        else
            let payload = kAdd state.Surfaces 2048<bytes>
            if endpointReadRecord port.Request payload (length * 1<bytes>) = 1 then
                if client.Sender <= 0 || replyTo <> client.Sender || sender <> client.Sender then
                    gpuDiscardReq state sender length payload
                else
                    let rc =
                        if kRd32 payload 0<bytes> = drawSolids then
                            if length < 12 then 0
                            else
                                let buf = gpuTakePresent sender payload
                                let ok =
                                    port.Render && state.Parent.IsNone && buf <> 0 && gpuRenderBatch buf payload length
                                if buf <> 0 then bufRelease buf
                                if ok then 1 else 0
                        elif port.Render then
                            gpuDiscardReq state sender length payload
                            0
                        elif state.Parent.IsSome && port.Brightness then -1
                        elif port.Brightness then
                            if length < 8 || kRd32 payload 0<bytes> <> GPU_SET_BRIGHTNESS then -1
                            else
                                let v = kRd32 payload 4<bytes>
                                if v < 0 then gpuBrightnessPct else gpuSetBrightness v
                        elif (kRd32 payload 0<bytes> &&& 0xFF00) = 0x0400 then gpuTypedHandle state port sender owner length payload
                        else gpuLegacyRequest state port sender owner length payload
                    endpointTrySendTo port.Response sender (rc + 2) |> ignore

// ============================================================================
// Kernel console as a surface (track J).  putc only appends to base.fs's
// log ring (logRingPos counts every byte ever written); nothing draws on the
// printing CPU.  The GPU proc owns the console: gpuConAdopt (at its start,
// after the bind) allocates a kernel store for the band (it can exceed a
// buf's 2 MiB) and registers it as the bottom surface.  At every wake
// (requests, or every gpuOutPeriodUs) the GPU proc tails the ring from
// gpuLogTail to logRingPos, renders the new bytes into the store with gfx's
// console renderer (drawing target temporarily switched to the store) and
// composes the damaged box.  When the ring has lapped the tail, the lost
// bytes are counted in gpuLogDrops and the tail jumps forward.
// ============================================================================

// Drawing target switch is local to one console drain.
let private gpuTargetPush (addr: KPtr) stride w h =
    let previous = struct (gpuFbK (), gpuFbStride, gpuFbWidth, gpuFbHeight, gpuDirtyAny, gpuDirtyX0, gpuDirtyY0, gpuDirtyX1, gpuDirtyY1)
    gpuSetFb addr
    gpuFbStride <- stride
    gpuFbWidth <- w
    gpuFbHeight <- h
    gpuDirtyAny <- 0
    previous

let private gpuTargetPop (struct (addr, stride, w, h, dirty, x0, y0, x1, y1)) =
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
    if state.ConSid >= 0 && gpuLogAvail () > 0 then
        let w = gpuSurfGet state state.ConSid 4
        let previous = gpuTargetPush state.ConStore (w * 4) w gpuConBandH
        conDrainQueued ()
        let any = gpuDirtyAny
        let x0 = gpuDirtyX0
        let y0 = gpuDirtyY0 + gpuConBandY
        let x1 = gpuDirtyX1
        let y1 = gpuDirtyY1 + gpuConBandY
        gpuTargetPop previous
        if any = 1 then gpuSurfComposeBox state x0 y0 x1 y1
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
    let lo = gpuMax 0 (head - (logRingSize - 1024))
    let mutable i = head - 1
    let mutable k = 0
    while i > lo && k <= n do
        if gpuLogByte (i - 1) = 10 then k <- k + 1
        if k <= n then i <- i - 1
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
    let previous = gpuTargetPush store (int stride) w bandH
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
    // Defer intermediate window damage until the desktop and console match
    // the new output. Negotiation and retained client buffers stay in place.
    state.Redraw <- true
    gpuResizeWindows state w h
    state.Redraw <- false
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
        if w > 2 * gpuFrame && h > gpuTitleH + gpuFrame then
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

// Parent events already carry surface-local coordinates and evdev codes.
let private gpuParentEvent (state: GpuSurfaceState) (p: ParentSurface) source length =
    let data = kAdd state.Surfaces 2048<bytes>
    if length < 12 || length > 64 || length &&& 3 <> 0 ||
       endpointReadRecord p.Events data (length * 1<bytes>) <> 1 then p.Open <- false
    elif kRd32 data 8<bytes> = p.Sid then
        let sid = state.FocusSid
        if gpuTypedMsg data length COMP_EV_CLOSE_SIZE COMP_EV_CLOSE_HDR then p.Open <- false
        elif gpuTypedMsg data length COMP_EV_CONFIGURE_SIZE COMP_EV_CONFIGURE_HDR then
            let q = kStruct<CompEvConfigure> data
            if q.Serial >= p.Serial then
                p.Serial <- q.Serial
                p.Dirty <- true
        elif gpuTypedMsg data length COMP_EV_FOCUS_SIZE COMP_EV_FOCUS_HDR then
            let q = kStruct<CompEvFocus> data
            p.Focused <- q.In = 1
            if not p.Focused then
                match state.Shell with
                | Some shell when Composit.Shell.PanelCore.isOpen shell.Panel ->
                    Composit.Shell.PanelCore.dismiss shell.Panel
                    state.Redraw <- true
                | _ -> ()
                state.Buttons <- 0
                state.DragSid <- -1
                state.GrabSid <- -1
            if sid >= 0 then
                gpuSurfSet state sid gpuSurfFocusPending (if p.Focused then 2 else 1)
                gpuEventControl state sid
        elif p.Focused then
            if gpuTypedMsg data length COMP_EV_KEY_SIZE COMP_EV_KEY_HDR then
                let q = kStruct<CompEvKey> data
                match state.Shell with
                | Some shell when Composit.Shell.PanelCore.isOpen shell.Panel ->
                    if q.Value <> 0 then panelAction state shell (Composit.Shell.PanelCore.key shell.Panel q.Code)
                | _ when sid >= 0 ->
                    if not (gpuEventKey state sid q.Code q.Value q.Tsc q.Mods) then gpuWindowFocus state -1
                | _ -> ()
            elif gpuTypedMsg data length COMP_EV_POINTER_SIZE COMP_EV_POINTER_HDR then
                let q = kStruct<CompEvPointer> data
                source.Dx <- gpuClamp (q.X >>> 8) 0 (state.Width - 1) - state.PointerX
                source.Dy <- gpuClamp (q.Y >>> 8) 0 (state.Height - 1) - state.PointerY
                gpuPointerApply state source q.Tsc
            elif gpuTypedMsg data length COMP_EV_BUTTON_SIZE COMP_EV_BUTTON_HDR then
                let q = kStruct<CompEvButton> data
                gpuWindowButton state (q.Code - 0x110) q.Value q.Tsc
            elif gpuTypedMsg data length COMP_EV_AXIS_SIZE COMP_EV_AXIS_HDR && sid >= 0 && not (shellCaptures state state.PointerY) then
                let q = kStruct<CompEvAxis> data
                gpuEventAxis state sid q.Wheel q.HWheel q.Tsc
        gpuSurfFlushDirty state

// The same compositor loop serves a physical output or a parent's surface.
let private gpuRun (capturePorts: CaptureServerPorts option) (ports: GpuServerPort[]) (inputs: RecvEndpoint list) console renderer audio applicationDesktop parent width height shell =
    putS "[GPU-P] started\n"
    bufCapStrict ()
    let surfaces = pageAllocK ()
    if not (kIsNull surfaces) then
        kZero surfaces pageBytes
        let clients = Array.map (fun port -> { Port = port; Sender = 0; Retired = int64 port.Request = 0L }) ports
        let state = gpuSurfaceState surfaces clients console renderer applicationDesktop parent width height shell
        state.PointerX <- width / 2
        state.PointerY <- height / 2
        if applicationDesktop then
            state.Redraw <- true
            gpuSurfFlushDirty state
        else gpuConAdopt state ()
        let input = { Source = 0 }
        let capture = Option.map gpuCaptureCreate capturePorts
        let sources = Array.zeroCreate (List.length inputs)
        List.iteri (fun i rx -> sources.[i] <- { Rx = rx; Dx = 0; Dy = 0; AbsX = -1; AbsY = -1; Mods = 0; EatKey = 0 }) inputs
        let clientCount = clients.Length
        let captureIndex = clientCount + sources.Length
        let events =
            Array.init (captureIndex + 1) (fun i ->
                if i < clientCount then
                    let client = clients.[i]
                    if client.Retired then Never else gpuRecv input i (endpointRecvEvent client.Port.Request)
                elif i < captureIndex then gpuRecv input i (endpointRecvEvent sources.[i - clientCount].Rx)
                else
                    match capture with
                    | Some c -> gpuRecv input i (endpointRecvEvent c.Ports.CaptureCommand)
                    | None -> Never)
        let combine () =
            let mutable combined = Never
            let mutable index = events.Length - 1
            while index >= 0 do
                combined <- Choose(events.[index], combined)
                index <- index - 1
            combined
        let mutable wait = combine ()
        if shell.IsSome then
            putS "[HOME] ready "; putd width; putc 32; putd height; nl ()
        let mutable first = 0
        let mutable running = true
        while running do
            let msg = gpuNextEvent events wait first
            if parent.IsNone then gpuSliceT0 <- int64 (cycles ())
            let mutable retired = false
            if msg <> NOT_READY then
                let i = input.Source
                first <- (i + 1) % events.Length
                if i < clientCount then
                    gpuServe state (i + 1) msg
                    retired <- clients.[i].Retired
                elif i < captureIndex then
                    let source = sources.[i - clientCount]
                    match parent with
                    | Some p -> gpuParentEvent state p source msg
                    | None ->
                        if msg = ENDPOINT_CLOSED then retired <- true
                        else
                            let struct (status, value, lo, hi) = endpointTryRead3 source.Rx
                            if status = 1 then gpuDesktopInput state source msg value (int64 (inputStamp lo hi))
                else
                    match capture with
                    | Some c -> gpuCaptureRequest c gpuFbWidth gpuFbHeight msg
                    | None -> ()
                if retired then events.[i] <- Never
            match audio with
            | Some device when gpuOutServiceMaybe state device -> gpuDisplayResizeMaybe state
            | _ -> ()
            gpuSurfPromote state ()
            gpuEventControls state ()
            match parent with
            | Some p ->
                running <- p.Open
                if p.Dirty then gpuSurfFlushDirty state
            | None -> gpuConDrain state ()
            if state.Redraw then gpuSurfFlushDirty state
            match capture with
            | Some c when c.Attached && not state.Redraw ->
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
                    let launched = desktop.Launch index
                    desktop.Panel <- desktop.Current ()
                    state.Redraw <- true
                    match launched with
                    | Some port ->
                        clients.[slot] <- { Port = port; Sender = 0; Retired = false }
                        events.[slot] <- gpuRecv input slot (endpointRecvEvent port.Request)
                        wait <- combine ()
                    | None -> ()
            | _ -> ()
            if retired then wait <- combine ()
        for i = 0 to clients.Length - 1 do
            if not clients.[i].Retired then
                gpuCliDropSurfaces state (i + 1)
                gpuCloseServerPort clients.[i].Port
        pageFreeK surfaces
    else
        gpuCloseServerPorts ports
        Option.iter captureClosePorts capturePorts

let gpuProc capture ports inputs console renderer audio applicationDesktop =
    gpuRun capture ports inputs console renderer (Some audio) applicationDesktop None gpuFbWidth gpuFbHeight None

// --- Client side: one outstanding request per lane. The sending ticket
// is closed on timeout, so a late reply cannot satisfy a subsequent call.
type GpuClient = private { mutable Port: GpuPort }

let gpuClientAvailable (client: GpuClient) = gpuPortAvailable client.Port
let gpuClientEvents (client: GpuClient) = endpointRecvEvent client.Port.Events

let gpuClose (client: GpuClient) =
    gpuClosePort client.Port
    client.Port <- gpuNoPort

let gpuOpen port =
    let connection = { Port = port }
    if gpuPortAvailable port then
        if endpointTrySend port.Send 0 <> 1 || syncUntil (endpointRecvEvent port.Reply) (deadlineInMs 4000L<ms>) <> 3 then
            gpuClose connection
    connection

let private gpuEnqueue (client: GpuClient) msg buf =
    let port = client.Port
    let receiver = endpointReceiverForSend port.Send
    if receiver <= 0 then
        gpuClose client
        msgRelease msg
        false
    elif buf <> 0 && bufShareTo buf receiver <> 1 then
        msgRelease msg
        false
    else
        let sent = endpointTrySendRecordTo port.Send receiver (msgPayloadK msg) (msgSize msg * 1<bytes>)
        if sent <> 1 && buf <> 0 then bufCancelGrant buf receiver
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
    if not (gpuEnqueue client msg buf) then -1
    else
        let reply = syncUntil (endpointRecvEvent client.Port.Reply) (deadlineInMs budget)
        if reply < 0 then
            gpuClose client
            -1
        else reply - 2

let gpuCall client msg buf = gpuCallWithin 500L<ms> client msg buf

// Creating the initial window is part of connecting. The GPU can still be
// rendering the console's boot backlog after acknowledging the open.
let gpuCreateWindow client msg = gpuCallWithin 4000L<ms> client msg 0

let gpuDestroyWindow client sid =
    let m = msgAlloc COMP_SURF_DESTROY_SIZE
    if m <= 0 then false
    else
        let mutable q = kStruct<CompSurfDestroy> (compMsgInit (msgPayloadK m) COMP_SURF_DESTROY_HDR)
        q.Sid <- sid
        q.Pad <- 0
        gpuCall client m 0 = 1

let gpuPresentFrame client sid serial buf stride grant =
    let m = msgAlloc COMP_SURF_PRESENT_SIZE
    if m <= 0 then -1
    else
        let mutable q = kStruct<CompSurfPresent> (compMsgInit (msgPayloadK m) COMP_SURF_PRESENT_HDR)
        q.Sid <- sid
        q.Stride <- stride
        q.Buf <- int64 buf
        q.Fence <- 0L
        q.Fmt <- COMP_FMT_XRGB8888
        q.Serial <- serial
        q.Dx <- 0
        q.Dy <- 0
        q.Dw <- 0
        q.Dh <- 0
        gpuCall client m (if grant then buf else 0)

let gpuQueueDemoPresent (client: GpuClient) sid buf =
    let m = msgAlloc 32
    if m <= 0 then false
    else
        msgWriteI32 m 0 GPU_SURF_PRESENT
        msgWriteI32 m 4 sid
        msgWriteI32 m 8 buf
        msgWriteI32 m 12 0
        msgWriteI32 m 16 0
        gpuEnqueue client m buf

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

let private gpuParentPresent client sid w h pixels first second serial =
    // Only reuse a snapshot after the parent releases its frame reference.
    let buf = if bufRefs first = 1 then first elif bufRefs second = 1 then second else 0
    let m = if buf = 0 then 0 else msgAlloc COMP_SURF_PRESENT_SIZE
    if m <= 0 then false
    else
        let mutable offset = 0
        let length = w * h * 4
        while offset < length do
            let count = min (length - offset) (bufSpan buf offset)
            kCopy (bufAtPtr buf offset count) (kAdd pixels (offset * 1<bytes>)) (count * 1<bytes>)
            offset <- offset + count
        let mutable q = kStruct<CompSurfPresent> (compMsgInit (msgPayloadK m) COMP_SURF_PRESENT_HDR)
        q.Sid <- sid
        q.Stride <- w * 4
        q.Buf <- int64 buf
        q.Fence <- 0L
        q.Fmt <- COMP_FMT_XRGB8888
        q.Serial <- serial
        q.Dx <- 0
        q.Dy <- 0
        q.Dw <- 0
        q.Dh <- 0
        gpuCall client m buf = 1

let private gpuParentCreate client w h =
    let m = msgAlloc COMP_SURF_CREATE_SIZE
    if m <= 0 then -1
    else
        let mutable q = kStruct<CompSurfCreate> (compMsgInit (msgPayloadK m) COMP_SURF_CREATE_HDR)
        q.W <- w
        q.H <- h
        q.Flags <- COMP_F_OPAQUE ||| COMP_F_DECORATED ||| COMP_F_HIDE_POINTER
        q.X <- 0
        q.Y <- 0
        q.Pad <- 0
        gpuCreateWindow client m

let private gpuHostedProc (outer: GpuPort) (ports: GpuServerPort[]) w h shell =
    bufCapStrict ()
    let client = gpuOpen outer
    let sid =
        if w < gpuWindowMin || h < gpuWindowMin || w > gpuDesktopMaxW || h > gpuDesktopMaxH ||
           not (gpuClientAvailable client) || int64 outer.Events = 0L then -1
        else gpuParentCreate client w h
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
        let pages = bytesToPagesCeil (int64 size * 1L<bytes>)
        let pixels = pageAllocContiguousK (int pages)
        let first = bufAllocTry size
        let second = bufAllocTry size
        if not (kIsNull pixels) && first <> 0 && second <> 0 then
            let p =
                { Pixels = pixels; Events = outer.Events; Sid = sid; Serial = serial; Open = true
                  Dirty = false; Focused = focused
                  Present = fun s -> gpuParentPresent client sid w h pixels first second s }
            putS "[NEST] parent surface configured\n"
            gpuRun None ports [outer.Events] 0L<sendendpoint> None None true (Some p) w h shell
        else gpuCloseServerPorts ports
        if first <> 0 then bufRelease first
        if second <> 0 then bufRelease second
        if not (kIsNull pixels) then pageFreeContiguousK pixels pages
    gpuClose client

let gpuNestedProc outer ports w h = gpuHostedProc outer ports w h None

let gpuDesktopProc outer w h shell =
    gpuHostedProc outer (Array.create gpuSurfMax gpuNoServerPort) w h (Some shell)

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
