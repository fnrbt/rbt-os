[<AutoOpen>]
module GpuComp

module Shell = ShellClient
module Server = SceneClient
module Window = Composit.Desktop.Window
module WM = CompositImage
module Loop = LoopWire
module Scene = Composit.ScenePolicy
module Graph = Composit.Desktop.Scene
module Slices = Drawing.Slices
module FrameLayers = Drawing.FrameLayers
module PrismLayout = Composit.PrismLayout
module PrismMotion = Composit.Motion
module Theme = Composit.Shell.Theme
module PrismSurface = Composit.Shell.PrismSurface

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
let gpuSurfMax = CompositWire.capacity
let private gpuSurfFlags = 12
let private gpuSurfSerial = 13
let private gpuSurfBufW = 14
let private gpuSurfBufH = 15
let private gpuSurfFull = 16
// The SceneShows serial assigned to this slot's latest show. An int64: use kRd64 and
// kWr64, since gpuSurfGet and gpuSurfSet would truncate it.
let private gpuSurfSceneShow = 18
// Cached delivery readiness for the input and writable wait sets.
let private gpuSurfDelivery = 21
let private gpuSurfDamageX = 22
let private gpuSurfDamageY = 23
let private gpuSurfDamageW = 24
let private gpuSurfDamageH = 25
let private gpuSurfWindow = 26
let private gpuSurfFenceDeadline = 27
// The shown buffer is a GPU image capability, decided once on acceptance.
let private gpuSurfImage = 28
// What the shown buffer refers to: 0 ordinary pixels, a render lease key, or -1
// for a bad marker. Only a window with a delegation ever has one.
let private gpuSurfLease = 29
let private gpuSurfAwaitFrame = 30
// Application images of layered nested frames finished by the host GPU for this window.
let private gpuSurfScenes = 31
open WindowPolicy
open Presentation
// GT fence test for fenced presents: J3's gpuFenceDone (gpu_bo.fs, a
// lock-free read of the timeline breadcrumb).  GT work itself goes by
// message to gtReqRing.
let gpuFenceSignaled (f: int) = gpuFenceDone f
// PrismSurface has no classic art or glass: a classic style maps to Prism.
let private gpuSurfaceName (theme: Theme.Theme) =
    match theme.TabStyle with
    | Theme.Sumi -> "sumi"
    | Theme.Solstice -> "solstice"
    | _ -> "prism"

// Glass samples only the public backdrop. Behind a classic wallpaper it is
// opaque: neither client pixels nor an earlier wallpaper may show through.
let private gpuConfigureSurface (look: Theme.Appearance) =
    PrismSurface.configure (gpuSurfaceName look.Wallpaper) (gpuSurfaceName look.Panel)
    if not (Theme.isShowcase look.Wallpaper) then PrismSurface.selectBackdrop None

let private gpuParseLook (spec: string) : Theme.Appearance =
    match Theme.parseAppearance spec with
    | Some look -> look
    | None -> Theme.preset Theme.wm2Theme

// Idempotent. A hosted desktop applies its theme before it creates its panel.
// Takes a theme name or a full appearance spec.
let gpuApplyTheme (spec: string) : Theme.Appearance =
    let look = gpuParseLook spec
    Theme.setAppearance look
    gpuConfigureSurface look
    Composit.WindowDecorations.syncFromTheme ()
    look

// Showcase wallpapers and their 1/8 blurred atlases live 100% off-heap in
// FrozenBuf / bufAllocPrivate (services/graphics/prism_surface.fs), keeping
// the compositor's Cheney copying heap compact (< 16 MiB live even at 5K 5120x2880).
let private gpuWallpaperBytes (_width: int) (_height: int) = 0L

let private gpuStandardHeap = 33554432L

/// HiDPI integer display scale factor (2x at 4K/5K: 5120x2880 -> 2560x1440 logical).
let gpuDisplayScale (panelWidth: int) (panelHeight: int) : int =
    TongaNative.displayScaleFor panelWidth panelHeight

/// Logical desktop dimensions for a physical scanout resolution.
let gpuLogicalSize (panelWidth: int) (panelHeight: int) : struct (int * int * int) =
    TongaNative.logicalDesktopSize panelWidth panelHeight

/// Heap of an output whose wallpaper is fixed by its initial appearance.
let gpuDesktopHeap (spec: string) width height =
    let wallpaper = if Theme.isShowcase (gpuParseLook spec).Wallpaper then gpuWallpaperBytes width height else 0L
    heapSize ((gpuStandardHeap + wallpaper) * 1L<bytes>)

/// Heap of a hosted desktop, whose user may pick a wallpaper at any time.
let gpuLiveDesktopHeap (atLeast: int64) width height =
    heapSize ((max gpuStandardHeap atLeast + gpuWallpaperBytes width height) * 1L<bytes>)

// A spawn copies the module state its child can reach. Through the appearance
// callback that is this whole compositor, so detach it (and the wallpaper).
// Theme reads inside see the module default: capture the appearance before.
let private gpuWithoutDesktop spawn =
    Rbt.Renderer.Raster.withoutDesktop (fun () -> Composit.Shell.Services.withoutDesktop spawn)

type HostedOverlayAction =
    | OverlayNone
    | OverlayFocusWindow of int
    | OverlaySelectSource of int
    | OverlaySwitchWorkspace of int
    | OverlayFocusOrOpen of title: string * onExisting: (unit -> unit) * onOpen: (unit -> GpuServerPort option)

type HostedOverlay =
    { // Reserved rows, which follow the panel style.
      TopInset: unit -> int
      PopupBounds: unit -> struct (int * int)
      Blit: int64 -> int -> int -> int -> int -> int -> unit
      Captures: int -> int -> bool
      Move: int -> int -> bool
      Button: int -> int -> bool -> HostedOverlayAction
      // Evdev code and pressed. None leaves the key to the focused window.
      Key: int -> bool -> HostedOverlayAction option
      ToggleLauncher: unit -> unit
      ToggleAppearance: unit -> unit
      SetWorkspace: int -> unit
      SetReducedMotion: bool -> unit
      Dismiss: unit -> bool
      Resize: int -> int -> unit
      UpdateWindows: (int * string * bool)[] -> unit
      Tick: bool -> int -> bool
      // True while a panel transition needs further ticks.
      IsAnimating: unit -> bool
      OnBoot: unit -> GpuServerPort option[]
      Wakes: (Event * (int -> GpuServerPort option))[]
      // Render lanes for the clients granted a render channel. The compositor
      // closes the factory when it ends. None grants nobody.
      MachineRenders: Render.Factory option }

// Lease keys never repeat within one compositor, so that a key of one client or
// of an earlier session cannot name an image of another.
type private RenderSource = { Factory: Render.Factory; mutable LastKey: int }

// Host half of one client's render channel. One worker lane at a time, taken from
// the factory by the first draw of a session.
type private RenderSession =
    { Issuer: RenderSource
      Requests: RecvEndpoint
      Replies: SendEndpoint
      mutable Peer: int              // fixed by the first request
      mutable Lane: Render.Port option
      mutable Expected: int
      mutable Failed: bool           // refuses every draw until the client ends it
      mutable Leases: RenderLease[]
      mutable Serving: bool }

// The clipboard of one output. Allows says whether the focused window in this slot
// may open the chooser now.
type private PasteSeat = { Chooser: PasteDesktop.State; mutable Allows: int -> bool }

// Slot is the client's focused window, or -1. Client is None once the session ended.
type private PasteAccess = { mutable Slot: int; mutable Client: Paste.Client option }

type private PasteSession =
    { Server: PasteWire.Server; Binding: PasteService.Binding; Access: PasteAccess }

type private GpuServerClient =
    { Port: GpuServerPort; Render: RenderSession option; Paste: PasteSession option
      mutable Sender: int; mutable Retired: bool }

let private gpuDropLease (lease: RenderLease) =
    bufRelease lease.LeaseImage
    vgpuReapImages ()

// Frames already shown keep references of their own.
let private gpuRenderStop (s: RenderSession) =
    let leases = s.Leases
    s.Leases <- [||]
    for lease in leases do gpuDropLease lease
    match s.Lane with
    | Some lane ->
        s.Lane <- None
        Render.close lane
    | None -> ()

let private gpuRenderClose (s: RenderSession) =
    if s.Serving then
        s.Serving <- false
        gpuRenderStop s
        endpointCloseRecv s.Requests |> ignore
        endpointCloseSend s.Replies |> ignore

// The client may still write to its envelope, so the worker gets a private copy.
let private gpuFreezeEnvelope envelope =
    let length = bufLen envelope
    let copy = if Render.validEnvelopeLength length then bufAllocTry length else 0
    if copy = 0 then noFrozenBuf
    else
        let frozen = if bufCopy copy 0 envelope 0 length = length then bufFreeze copy else noFrozenBuf
        if frozen = noFrozenBuf then bufRelease copy
        frozen

// Only a finished GPU image counts. A software readback, a draw without an image
// and a timeout all end the session.
let private gpuRenderSubmit (s: RenderSession) (lane: Render.Port) serial width height commands =
    if lane.Next <> serial || Render.submit lane commands <> serial then RenderGuest.ended
    else
        let struct (kind, image) = NativeRender.collectFrame lane serial width height
        let key = if kind = Render.image && vgpuImageFits image width height then renderNextKey s.Issuer.LastKey else 0
        if key = 0 then
            if image > 0 then
                bufRelease image
                vgpuReapImages ()
            RenderGuest.ended
        else
            s.Issuer.LastKey <- key
            let lease = { LeaseKey = key; LeaseSerial = serial; LeaseW = width; LeaseH = height
                          LeaseImage = image; LeaseShown = false }
            let struct (kept, dropped) = renderLeaseAdd s.Leases lease
            s.Leases <- kept
            for old in dropped do gpuDropLease old
            s.Expected <- serial + 1
            key

// Bounded by collectFrame. A worker still starting, a factory without a free lane
// or a lack of memory changes nothing: the client may send the serial again.
let private gpuRenderDraw (s: RenderSession) serial width height envelope =
    if s.Failed || not (RenderGuest.admits s.Expected serial width height envelope) then RenderGuest.ended
    else
        if s.Lane.IsNone && serial = 1 then s.Lane <- Render.mint s.Issuer.Factory
        match s.Lane with
        | None -> RenderGuest.notReady
        | Some lane when not (Render.readyForDraw lane) ->
            if lane.Closed then RenderGuest.ended else RenderGuest.notReady
        | Some lane ->
            let commands = gpuFreezeEnvelope envelope
            if commands = noFrozenBuf then RenderGuest.notReady
            else
                let result = gpuRenderSubmit s lane serial width height commands
                // A queued envelope has its own reference.
                bufFrozenRelease commands
                result

let private gpuRenderServe (s: RenderSession) length =
    let peer = endpointSenderForRecv s.Requests
    // Both halves must belong to one process and stay with it. That need not be
    // the process which holds the window: a VM bridge may use two.
    if length <= 0 || peer <= 0 || endpointReceiverForSend s.Replies <> peer || (s.Peer <> 0 && s.Peer <> peer) then
        gpuRenderClose s
    else
        s.Peer <- peer
        match WireIpc.receive s.Requests length with
        | None -> gpuRenderClose s
        | Some frame ->
            let request = RenderGuest.decode frame
            let result =
                match request with
                | Some (RenderGuest.Draw (serial, width, height, envelope)) ->
                    let drawn = gpuRenderDraw s serial width height envelope
                    if drawn = RenderGuest.ended then
                        s.Failed <- true
                        gpuRenderStop s
                    drawn
                | Some RenderGuest.End ->
                    gpuRenderStop s
                    s.Expected <- 1
                    s.Failed <- false
                    RenderGuest.finished
                | None -> RenderGuest.ended
            WireIpc.discard frame
            match request with
            | Some known when WireIpc.trySend s.Replies peer (RenderGuest.reply known result) -> ()
            | _ -> gpuRenderClose s

// The closures hold the session, not a slot which may be reused. Each yields 1 once
// its session has ended, so that the owner collects the events again.
let private gpuRenderEvents (client: GpuServerClient) (events: ResizeArray<Event>) =
    match client.Render with
    | Some s when s.Serving && not client.Retired ->
        let add source (handler: int -> unit) =
            events.Add(Wrap(source, fun value ->
                if s.Serving then handler value
                if s.Serving then 0 else 1))
        add (endpointRecvEvent s.Requests) (gpuRenderServe s)
        add (ReceiverClosed s.Replies) (fun _ -> gpuRenderClose s)
    | _ -> ()

// Only the composer's name identifies the app, so a lane without one is refused. The
// title of a marked lane may come from its guest: use the label, even if it is empty.
let private gpuPasteSession (seat: PasteSeat) (port: GpuServerPort) : PasteSession option =
    let access : PasteAccess = { Slot = -1; Client = None }
    let name = match port.Marking with Some (struct (label, _)) -> label | None -> port.AppTitle
    match gpuPasteServer port (fun () -> if access.Slot >= 0 then access.Client else None) with
    | Some server when name <> "" ->
        let binding = PasteDesktop.connect seat.Chooser name
        let granted = PasteService.client binding
        // Only a new request needs a quiet seat. Refusing a poll would cancel it.
        access.Client <-
            Some (Paste.makeClient
                    (fun (sensitive: bool) (data: byte[]) -> Paste.offer granted sensitive data)
                    (fun () -> if seat.Allows access.Slot then Paste.request granted else None)
                    (fun () -> Paste.close granted))
        Some { Server = server; Binding = binding; Access = access }
    | Some server ->
        PasteWire.close server
        None
    | None -> None

// The window lost the focus: cancel its ticket and the prompt.
let private gpuPasteLeave (chooser: PasteDesktop.State) (s: PasteSession) =
    if s.Access.Slot >= 0 then
        s.Access.Slot <- -1
        PasteWire.invalidate s.Server
        PasteDesktop.blur chooser

let private gpuPasteClose (chooser: PasteDesktop.State) (s: PasteSession) =
    gpuPasteLeave chooser s
    if s.Access.Client.IsSome then
        s.Access.Client <- None
        PasteService.disconnect s.Binding
        PasteWire.close s.Server

let private gpuPasteEvents (client: GpuServerClient) (events: ResizeArray<Event>) =
    match client.Paste with
    | Some s when s.Access.Client.IsSome && not client.Retired -> PasteWire.addRequests s.Server events
    | _ -> ()

// A render channel which cannot be served is closed at once, so that its client
// does not wait for it.
let private gpuServerClient (seat: PasteSeat) (renders: RenderSource option) (port: GpuServerPort) : GpuServerClient =
    let retired = int64 port.Request = 0L
    let session =
        match renders with
        | Some issuer when not retired && renderGranted (int64 port.RenderRequests) (int64 port.RenderReplies) true ->
            Some { Issuer = issuer; Requests = port.RenderRequests; Replies = port.RenderReplies
                   Peer = 0; Lane = None; Expected = 1; Failed = false; Leases = [||]; Serving = true }
        | _ ->
            gpuCloseRenderPort port
            None
    { Port = port; Render = session; Paste = (if retired then None else gpuPasteSession seat port)
      Sender = 0; Retired = retired }

type private DeviceSeat(rx: RecvEndpoint) =
    interface GraphicsCaps.ISeat with
        member _.Read() =
            let struct (status, value, lo, hi) = endpointTryRead3 rx
            struct (status, value, int64 (inputStamp lo hi))

type private GpuInputSource =
    { Rx: RecvEndpoint
      Device: GraphicsCaps.ISeat option
      Index: int
      // Cached motion reply avoids polling the seat at every input barrier.
      mutable Pending: bool
      // Buttons this lane pressed and has not released, except presses ignored
      // during capture. Only this lane's release may end them.
      mutable Held: int
      // HID usages whose press ran a desktop shortcut, until their release.
      Taken: bool[] }

type DesktopShell =
    { Server: CompositImage.Instance
      Current: unit -> string[]
      Reopen: unit -> bool
      Clock: int64
      // Counters shown by the panel, as chosen by the launcher.
      Stats: unit -> Composit.Shell.Services.Stats
      // The managed shell started. Called once, before the first event.
      Ready: unit -> unit
      Launch: int -> GpuServerPort option
      Wayland: (Event * (unit -> GpuServerPort option)) option
      // Adds the launcher's current service events. Each does its own work and
      // returns 1 if the set of services changed, 0 otherwise.
      AddServices: (ResizeArray<Event> -> unit) option
      // The user changed the appearance. Later children start from this spec.
      Restyled: (string -> unit) option
      // Raw Inter 400 and 600 for the managed shell, or None for its own Noto.
      UiFaces: (byte[] * byte[]) option
      mutable Pending: int }

// A layered frame carries its scene behind the base pixels, so that it crosses
// a VM link like any other frame. The base has a matte where the application
// shows; the tail has these words and the visible rectangles. It never names a
// buffer or resource.
//   0 magic, 1 version, 2 total bytes, 3 base w|h<<16, 4 app w|h<<16,
//   5 rectangle count, 6 lease key or zero, 7 zero, then per rectangle three
//   x|y<<16 pairs: app origin, base origin, size. The rest of the header is zero.
// ReplaceRegions commits new application content: the lease named by the key, or
// without a key the pixels which follow the header in tightly packed rows. The key
// means something only to the render session of the same connection. PlaceRegions
// ends with the header and moves the content which the receiver already committed.
// Either may have no rectangles, if the application is hidden or covered.
[<Literal>]
let private gpuSceneMagic = 0x4E435352 // "RSCN"
[<Literal>]
let private gpuSceneVersion = 1
let private gpuSceneHeader = RENDER_SCENE_HEADER
[<Literal>]
let private gpuSceneRects = 8
let private gpuSceneMaxBytes = RENDER_SCENE_MAX_BYTES

// Pixels are borrowed until the frame is sent.
type private SceneContent =
    | ScenePixels of buffer: int * stride: int
    | SceneLease of key: int
    // The parent accepted this content before.
    | SceneHeld

// One layered frame of exactly SceneBytes. SceneShow identifies its content.
type private SceneFrame =
    { Content: SceneContent; SceneW: int; SceneH: int; SceneShow: int64; SceneBytes: int }

type private ChildSource =
    | FrozenPixels of backing: FrozenBuf * offset: int
    | LeasedImage of key: int

// The committed application of a nested desktop, apart from its visible parts. Owns
// the backing and one reference to the image. ChildImage is 0 if the CPU paints the
// backing; a lease always has an image.
type private ChildScene =
    { ChildSource: ChildSource; ChildW: int; ChildH: int; ChildSerial: int; mutable ChildImage: int }

// What a new front does to the child of its slot.
type private ChildChange =
    | DetachChild
    | KeepChild
    | AttachChild of ChildScene

let private gpuReleaseImage image =
    bufRelease image
    vgpuReapImages ()

let private gpuReleaseChild (child: ChildScene) =
    if child.ChildImage <> 0 then gpuReleaseImage child.ChildImage
    match child.ChildSource with
    | FrozenPixels (backing, _) -> bufFrozenRelease backing
    | LeasedImage _ -> ()

let private gpuChildPainted (child: ChildScene option) =
    match child with
    | Some current -> current.ChildImage = 0
    | None -> false

// Bytes of a frame with this base that ends with its header, or 0 if the base is
// too large.
let private gpuHeaderSceneBytes w h =
    let size = renderGpu1TargetBytes w h
    if size = 0 || size > gpuSceneMaxBytes - gpuSceneHeader then 0 else size + gpuSceneHeader

type private ParentSurface =
    { Pixels: KPtr
      // False if this output always sends flat frames.
      Layered: bool
      // Make room for a layered frame of exactly this many bytes, given the
      // outgoing damage. False = no memory: send a complete flat frame instead.
      // True may also mean that the parent holds both spares; Present then waits.
      EnsureScene: KPtr -> int -> bool
      // Composes layered frames from this output's own clients, if granted.
      // The compositor loop closes it.
      RenderLane: Render.Port option
      // The window left out of the base, or -1 while frames are flat.
      mutable SceneSid: int
      // One serial per accepted client frame, from 1 and never reused.
      mutable SceneShows: int64
      // The show in the frame now in flight and the one the parent holds, or 0.
      mutable SceneSubmitted: int64
      mutable SceneAccepted: int64
      mutable SceneRetry: Deadline
      Events: RecvEndpoint
      Sid: int
      mutable Serial: int
      mutable Dirty: KPtr
      mutable Open: bool
      // The parent or the user asked for the end, rather than a failure.
      mutable Closed: bool
      mutable Focused: bool
      Reply: RecvEndpoint
      mutable Blocked: Event
      Present: int -> KPtr -> Slices.Set -> SceneFrame option -> Event option }

// An output is supplied by the caller; lack of a parent is never a request
// for scanout. A surface grant has no connector, render clients or raw seat.
type private DisplayGrant =
    | Scanout of GraphicsCaps.IDisplay * CaptureServerPorts option * RecvEndpoint list * SendEndpoint * GtSurfacePort option * DisplayAudio * Render.Port option
    | Hosted of ParentSurface

// The surface page holds eight 256-byte slots and a 64-byte request.
// Its tail stores outgoing damage and each spare's outstanding repair;
// a physical compositor uses the outgoing slot for the console instead.
let private gpuDamageStorage surfaces = kAdd surfaces 2112<bytes>
let private parentMarkDirty (p: ParentSurface) x0 y0 x1 y1 =
    gpuRegionAdd p.Dirty x0 y0 x1 y1

// Retained provider raster, not a window: no input, focus, title, app
// surface token, global anchor or ability to choose a z-order.
type private CandidatePanel =
    { Slot: int; Image: int; Caret: int64; Width: int; Height: int
      mutable X: int; mutable Y: int }

// Tiling and motion for one output, inert until the appearance opts in. Surface
// fields stay logical: grants, serials and plans never see an animation. A
// slot in Live is painted, hit and damaged at ShownX/ShownY instead.
type private PrismOutput =
    { mutable On: bool
      // A shortcut may switch the last opted-in feature off. Keep the
      // shortcuts then, or the same key could not switch it on again.
      mutable KeepOn: bool
      Workspaces: PrismLayout.Workspace[]
      mutable Tiling: bool
      Windows: PrismLayout.Window[]
      Motions: PrismMotion.State[]
      Identity: int[]
      ShownX: int[]
      ShownY: int[]
      FromX: int[]
      FromY: int[]
      mutable Live: int
      mutable Moving: int
      // Hosted launches held at their first pose until the parent acknowledges
      // a frame with their content, and those in the frame now in flight.
      mutable LaunchHeld: int
      mutable LaunchSent: int
      mutable NextFrame: Deadline
      // Slots whose CONFIGURE waits while they glide to a new layout, and when
      // each is sent at the latest. ConfigDue means nothing for other slots.
      mutable ConfigHeld: int
      ConfigDue: Deadline[]
      // Slots resized by a glide which still show a frame of an earlier size. They
      // are on screen only where that frame and the target overlap. Unlike
      // ConfigHeld, this lasts until a frame of the new size is shown.
      mutable Retained: int
      mutable Gap: int
      mutable Reduced: bool
      // Requests for the next work step: new layout, new motion targets.
      mutable Reflow: bool
      mutable Kick: bool
      mutable SeenHidden: int
      // A press alone neither untiles nor snaps; the pointer has to move.
      mutable DragMoved: bool
      mutable DragFrom: PrismLayout.Bounds
      mutable ClickSid: int
      mutable ClickMs: int64 }

// Matches the workspace count of the scene actor.
let private prismWorkspaces = 4

// Any showcase style, motion or tiling opts in. A classic session without them
// keeps its own shortcuts, placement and title bar behaviour.
let private gpuOptedIn (look: Theme.Appearance) =
    look.Motion || look.Tiling || Theme.isShowcase look.Base || Theme.isShowcase look.Panel ||
    Theme.isShowcase look.Decoration || Theme.isShowcase look.Wallpaper

let private gpuSameStyle (a: Theme.Appearance) (b: Theme.Appearance) =
    a.Base.Name = b.Base.Name && a.Panel.Name = b.Panel.Name &&
    a.Decoration.Name = b.Decoration.Name && a.Wallpaper.Name = b.Wallpaper.Name

let private gpuPrismOutput (look: Theme.Appearance) =
    let slots = gpuSurfMax
    let on = gpuOptedIn look
    { On = on
      KeepOn = false
      Workspaces = Array.init prismWorkspaces (fun _ -> PrismLayout.createWorkspace ())
      Tiling = look.Tiling
      Windows = Array.init slots (fun _ -> PrismLayout.createWindow ())
      Motions = Array.init slots (fun _ -> PrismMotion.create ())
      Identity = Array.create slots 0
      ShownX = Array.create slots 0
      ShownY = Array.create slots 0
      FromX = Array.create slots 0
      FromY = Array.create slots 0
      Live = 0
      Moving = 0
      LaunchHeld = 0
      LaunchSent = 0
      NextFrame = deadlineNever
      ConfigHeld = 0
      ConfigDue = Array.create slots deadlineNever
      Retained = 0
      Gap = gpuClamp look.Gap 0 48
      Reduced = not look.Motion
      Reflow = on
      Kick = false
      SeenHidden = 0
      DragMoved = false
      DragFrom = PrismLayout.bounds 0 0 0 0
      ClickSid = -1
      ClickMs = 0L }

type private GpuSurfaceState = {
    Surfaces: KPtr
    Titles: string[]
    Clients: GpuServerClient[]
    // Shared by the clients of this output only.
    Paste: PasteDesktop.State
    // Composes layered nested frames. Granted by whoever started this output, a
    // physical one or a hosted desktop. No client can name it.
    SceneLane: Render.Port option
    Drawing: Drawing.Target
    Parent: ParentSurface option
    // This desktop's own input source, whatever output it is shown on.
    InputSeat: SourceSeat.State
    mutable Candidate: CandidatePanel option
    Display: GraphicsCaps.IDisplay option
    mutable Width: int
    mutable Height: int
    ApplicationDesktop: bool
    Shell: DesktopShell option
    mutable PopupRight: int
    mutable PopupBottom: int
    mutable MaxInputUs: int64
    mutable MaxWorkUs: int64
    mutable MaxPresentUs: int64
    // Layered application images and placements since the last report, and the
    // longest upload (with its wait), window paint and submission.
    mutable SceneUploads: int
    mutable SceneReuses: int
    mutable MaxWorkerUs: int64
    mutable MaxPaintUs: int64
    mutable MaxSubmitUs: int64
    mutable NextReport: Deadline
    Cursor: Rbt.Renderer.Types.Framebuffer
    Desktop: CompositImage.Instance
    mutable FocusFollowsMouse: bool
    // The appearance everything on screen was laid out and painted for. While
    // LookChanged, painting waits for gpuAdoptLook; LookDamage notes a skip.
    mutable Look: Theme.Appearance
    mutable LookChanged: bool
    mutable LookDamage: bool
    mutable TopInset: int
    UiFonts: DesktopHost.UiFonts option
    mutable Chrome: DesktopHost.Chrome option
    mutable Layer: Shell.Layer option
    Overlay: HostedOverlay option
    // A hosted desktop offers its overlay the keys. KeysTaken holds the evdev
    // codes whose press it consumed, so no window sees their release.
    OverlayKeys: bool
    KeysTaken: bool[]
    mutable PendingAttach: GpuServerPort option
    mutable Hidden: int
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
    // Raw motion capture. Never available on a nested output.
    mutable Relative: RelativePointer.State
    // Direct contacts, which never move this desktop's pointer.
    Touch: TouchSeat.State
    // The lane whose pointer holds its primary button down on the panel, or -1.
    mutable PanelLane: int
    mutable GrabSid: int
    mutable DragSid: int
    mutable DragEdges: uint32
    mutable Connected: int
    mutable Reaped: int
    mutable ReapWaiter: int
    mutable ConStore: KPtr
    mutable ConSid: int
    ConsoleOutput: SendEndpoint
    // GPU slices of the frame being presented, and the opaque shell above.
    Images: Slices.Set
    Covered: Slices.Coverage
    // Per surface: slices which arrived with a nested compositor's frame,
    // relative to it. Without a child, this process holds a reference to each
    // image. Otherwise they are the child's visible parts, without handles.
    Inherited: int[][]
    Children: ChildScene option[]
    // The display shows images, not just the CPU desktop.
    mutable ImagesShown: bool
    // Fires after the device revokes any image. Never unless a window, visible or
    // not, shows an image directly.
    mutable ImageWatch: Event
    mutable ImageFailures: int
    mutable ImageRetry: Deadline
    mutable ImageComposes: int
    Prism: PrismOutput
}

let private gpuSurfaceState surfaces clients (paste: PasteDesktop.State) console drawing applicationDesktop (parent: ParentSurface option) width height shell uiFonts desktop =
    match parent with
    | Some p ->
        p.Dirty <- gpuDamageStorage surfaces
        for i = 1 to 2 do
            gpuRegionAdd (kAdd p.Dirty (i * gpuRegionBytes)) 0 0 width height
    | None -> ()
    { Surfaces = surfaces
      Titles = Array.create gpuSurfMax ""
      Clients = clients
      Paste = paste
      SceneLane = None
      Drawing = drawing
      Parent = parent
      InputSeat = SourceSeat.create ()
      Candidate = None
      Display = None
      Width = width
      Height = height
      ApplicationDesktop = applicationDesktop
      Shell = shell
      PopupRight = 0
      PopupBottom = 0
      MaxInputUs = 0L
      MaxWorkUs = 0L
      MaxPresentUs = 0L
      SceneUploads = 0
      SceneReuses = 0
      MaxWorkerUs = 0L
      MaxPaintUs = 0L
      MaxSubmitUs = 0L
      NextReport = deadlineInMs 1000L<ms>
      Cursor = Graph.cursor ()
      Desktop = desktop
      FocusFollowsMouse = (Theme.defaultDecorationTheme ()).TabStyle = Theme.Wm2
      Look = Theme.currentAppearance ()
      LookChanged = false
      LookDamage = false
      TopInset = 0
      UiFonts = uiFonts
      Chrome = None
      Layer = None
      Overlay = None
      OverlayKeys = false
      KeysTaken = Array.create 768 false
      PendingAttach = None
      Hidden = 0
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
      Relative = RelativePointer.create 0
      Touch = TouchSeat.create ()
      PanelLane = -1
      GrabSid = -1
      DragSid = -1
      DragEdges = 0u
      Connected = 0
      Reaped = 0
      ReapWaiter = 0
      ConStore = kptrNull
      ConSid = -1
      ConsoleOutput = console
      Images = Slices.create ()
      Covered = Slices.coverage ()
      Inherited = Array.create gpuSurfMax [||]
      Children = Array.create gpuSurfMax None
      ImagesShown = false
      ImageWatch = Never
      ImageFailures = 0
      ImageRetry = deadlineNever
      ImageComposes = 0
      Prism = gpuPrismOutput (Theme.currentAppearance ()) }


// Surface fields are 64-bit slots; int fields go through gpuSurfGet/Set,
// field 8 (raw pixels, the console store) through gpuSurfGetK/SetK.
let private gpuSurfOff sid f = (sid * 256 + f * 8) * 1<bytes>
let private gpuSurfGet (state: GpuSurfaceState) (sid: int) (f: int) = int (kRd64 state.Surfaces (gpuSurfOff sid f))
let private gpuSurfSet (state: GpuSurfaceState) (sid: int) (f: int) (v: int) = kWr64 state.Surfaces (gpuSurfOff sid f) (int64 v)
let private gpuSurfGetK (state: GpuSurfaceState) (sid: int) (f: int) : KPtr = kRdPtr state.Surfaces (gpuSurfOff sid f)
let private gpuSurfSetK (state: GpuSurfaceState) (sid: int) (f: int) (k: KPtr) = kWrPtr state.Surfaces (gpuSurfOff sid f) k

// Where a surface is painted now. Only a live slot differs from its logical
// origin, and only a retained one from its logical size. After any change to
// either, project the slot before the next paint.
let private gpuLive (state: GpuSurfaceState) sid = state.Prism.Live &&& (1 <<< sid) <> 0
let private gpuShownX (state: GpuSurfaceState) sid =
    if gpuLive state sid then state.Prism.ShownX.[sid] else gpuSurfGet state sid 2
let private gpuShownY (state: GpuSurfaceState) sid =
    if gpuLive state sid then state.Prism.ShownY.[sid] else gpuSurfGet state sid 3
let private gpuRetained (state: GpuSurfaceState) sid = state.Prism.Retained &&& (1 <<< sid) <> 0
let private gpuShownSize (state: GpuSurfaceState) sid =
    let w = gpuSurfGet state sid 4
    let h = gpuSurfGet state sid 5
    if gpuRetained state sid then
        struct (min w (gpuSurfGet state sid gpuSurfBufW), min h (gpuSurfGet state sid gpuSurfBufH))
    else struct (w, h)

// Focus sample of a frame, 0..255. Without motion it is just active or not.
let private gpuShownFocus (state: GpuSurfaceState) sid =
    if gpuLive state sid then state.Prism.Motions.[sid].Focus
    elif WM.focused state.Desktop = sid then 255
    else 0

let private gpuMarking state s =
    let owner = gpuSurfGet state s 7
    if owner <= 0 then None else state.Clients.[owner - 1].Port.Marking

let private gpuDecorationMark state s : Composit.WindowDecorations.WindowMarking option =
    match gpuMarking state s with
    | Some (struct (label, accent)) -> Some { Label = label; AccentColor = accent; ForceSsd = true }
    | None -> None

let private gpuDecorated (state: GpuSurfaceState) s =
    (gpuSurfGet state s gpuSurfFull <> 1 && (gpuSurfGet state s gpuSurfFlags &&& COMP_F_DECORATED) <> 0) ||
    Option.isSome (gpuMarking state s)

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

// The showcase wallpaper, cached off-heap per size in FrozenBuf. Asking for it
// also selects it for the glass of panels and frames, so ask before rasterizing
// either. A physical output does without until it frames a window: an unframed
// Desktop Home covers all of it and has a wallpaper of its own.
let private gpuWallpaper (state: GpuSurfaceState) : PrismSurface.OffHeapBackdrop option =
    if Theme.isShowcase state.Look.Wallpaper && (state.Parent.IsSome || state.Chrome.IsSome || state.Overlay.IsSome) then
        Some (PrismSurface.wallpaperOffHeap state.Width state.Height)
    else None

let mutable winDemoFocusX = 0
let mutable winDemoFocusY = 0
let mutable winDemoFocusW = 0
let mutable winDemoFocusH = 0
let mutable winDemoFramedCount = 0

let private gpuNode state s =
    let chrome =
        match state.Chrome with
        | Some current -> current
        | None ->
            let created = gpuMakeChrome state
            state.Chrome <- Some created
            // The first frame on a physical output brings in the wallpaper.
            if (gpuWallpaper state).IsSome && state.Parent.IsNone && state.ApplicationDesktop then
                Server.request state.Desktop
            created
    let mark = gpuDecorationMark state s
    // The frame already shows a trusted label; do not repeat it as the title.
    let title =
        let raw = gpuTitle state s
        match mark with
        | Some m when m.Label <> "" && raw = m.Label -> ""
        | _ -> raw
    let struct (w, h) = gpuShownSize state s
    let sx = gpuShownX state s
    let sy = gpuShownY state s
    let isFocused = WM.focused state.Desktop = s
    if state.Parent.IsNone && w > 80 && h > 60 then
        if winDemoFramedCount < 1000000 then winDemoFramedCount <- winDemoFramedCount + 1
        if isFocused || winDemoFocusW = 0 then
            winDemoFocusX <- sx
            winDemoFocusY <- sy
            winDemoFocusW <- w
            winDemoFocusH <- h
    DesktopHost.node chrome s title isFocused (gpuShownFocus state s) mark sx sy w h


let private gpuVisible state sid =
    state.Hidden &&& (1 <<< sid) = 0 && WM.isVisible state.Desktop sid


// Read the retained grant here, never from the independently compiled
// drawing program. A resize can leave a smaller old image in this slot.
let private gpuBacked state sid w h =
    if not (kIsNull (gpuSurfGetK state sid 8)) then struct (w, h)
    elif gpuSurfGet state sid 1 = 0 then struct (0, 0)
    else struct (min w (gpuSurfGet state sid gpuSurfBufW), min h (gpuSurfGet state sid gpuSurfBufH))

let private gpuProjectAt state sid x y w h =
    let struct (pw, ph) = gpuBacked state sid w h
    let flags =
        (if gpuSurfGet state sid gpuSurfWindow = 1 then DrawWire.Window else 0) |||
        (if gpuDecorated state sid then DrawWire.Decorated else 0) |||
        (if gpuSurfGet state sid gpuSurfFlags &&& COMP_F_OPAQUE <> 0 then DrawWire.Opaque else 0)
    Server.project state.Desktop sid x y w h pw ph flags

let private gpuProject state sid =
    let struct (w, h) = gpuShownSize state sid
    gpuProjectAt state sid (gpuShownX state sid) (gpuShownY state sid) w h

// The actor plans moves, restores and drags from the projected box. Lend it
// the logical one for that call only, then return to what is on screen.
let private gpuPlanLogical state sid =
    if sid >= 0 && (gpuLive state sid || gpuRetained state sid) then
        gpuProjectAt state sid (gpuSurfGet state sid 2) (gpuSurfGet state sid 3) (gpuSurfGet state sid 4) (gpuSurfGet state sid 5)
let private gpuPlanDone state sid =
    if sid >= 0 && (gpuLive state sid || gpuRetained state sid) then gpuProject state sid

let private gpuChrome state sid =
    let node = gpuNode state sid
    DrawClient.margin state.Desktop (Window.paintMargin node)
    node

// The copy engine needs the actual clipped alpha extents, not just the
// client rectangle. Reserve the same raster tiles that a blend would read.
let private gpuTile state boxes bx by br bb x y (pixels: Rbt.Renderer.Types.Framebuffer) =
    if kIsNull boxes then Drawing.blend state.Drawing bx by br bb x y pixels
    else gpuRegionAdd boxes (max bx x) (max by y) (min br (x + pixels.W)) (min bb (y + pixels.H))

// The window whose pixels travel beside the base of a layered frame, or -1.
let private gpuSceneSid (state: GpuSurfaceState) =
    match state.Parent with
    | Some p -> p.SceneSid
    | None -> -1

// The parts of a nested desktop's slices inside one visible box. Collecting adds GPU
// images, and checks each capability again: the device may have revoked it since its
// frame was accepted. Painting copies a child without an image over the matte of its
// base. Places and sizes were checked on arrival.
let private gpuInherited (state: GpuSurfaceState) sid collect x y l t r b =
    let layers = state.Inherited.[sid]
    let child = state.Children.[sid]
    for i = 0 to layers.Length / Slices.Fields - 1 do
        let p = i * Slices.Fields
        let left = x + layers.[p + 3]
        let top = y + layers.[p + 4]
        let x0 = max l left
        let y0 = max t top
        let x1 = min r (left + layers.[p + 5])
        let y1 = min b (top + layers.[p + 6])
        if x0 < x1 && y0 < y1 then
            let sx = layers.[p + 1]
            let sy = layers.[p + 2]
            let w = layers.[p + 7]
            let h = layers.[p + 8]
            if collect then
                let image = match child with Some current -> current.ChildImage | None -> layers.[p]
                if vgpuImageFits image w h then
                    Slices.add state.Images image (sx + x0 - left) (sy + y0 - top) x0 y0 (x1 - x0) (y1 - y0) w h
            else
                match child with
                | Some current when current.ChildImage = 0 ->
                    match current.ChildSource with
                    | FrozenPixels (backing, offset) ->
                        Drawing.copyFrozen state.Drawing backing offset (w * 4) (left - sx) (top - sy) x0 y0 x1 y1
                    | LeasedImage _ -> ()
                | _ -> ()

// Record the visible GPU content of one surface.
let private gpuCollectSurface (state: GpuSurfaceState) sid x y l t r b =
    if sid = gpuSceneSid state then
        // A local slot number, not a buffer. These slices are never published.
        Slices.add state.Images (sid + 1) (l - x) (t - y) l t (r - l) (b - t)
            (gpuSurfGet state sid gpuSurfBufW) (gpuSurfGet state sid gpuSurfBufH)
    elif gpuSurfGet state sid gpuSurfImage = 1 then
        let image = gpuSurfGet state sid 1
        let w = gpuSurfGet state sid gpuSurfBufW
        let h = gpuSurfGet state sid gpuSurfBufH
        if vgpuImageFits image w h then
            Slices.add state.Images image (l - x) (t - y) l t (r - l) (b - t) w h
    else gpuInherited state sid true x y l t r b

// The actor selects and clips operations. Resolve slot capabilities only
// while executing the current box. No client request runs inside this loop.
// A collecting pass draws nothing: in the same order, GPU images add slices
// and everything above cuts them.
let private gpuExecuteBox (state: GpuSurfaceState) boxes collect preserve bx by br bb =
    let reserve = not (kIsNull boxes)
    let alpha = collect || Drawing.alpha state.Drawing
    let tile x y pixels =
        if collect then Slices.occludeTile state.Images bx by br bb x y pixels
        else gpuTile state boxes bx by br bb x y pixels
    let layers =
        (if reserve then DrawWire.Reservations else 0) |||
        (if preserve then DrawWire.Preserve else 0) ||| (if alpha then DrawWire.Alpha else 0) |||
        (if state.Layer.IsSome then DrawWire.ShellLayer else 0) |||
        (if state.ApplicationDesktop then DrawWire.ApplicationDesktop else 0) |||
        (if state.Overlay.IsSome then DrawWire.Panel else 0) |||
        (if state.PointerOn then DrawWire.Pointer else 0) |||
        (if state.PointerHidden then DrawWire.PointerHidden else 0)
    let plan = Server.paint state.Desktop state.Hidden layers bx by br bb
    let granted = DrawClient.grantedSlots plan
    let mutable command = DrawClient.next state.Desktop
    let mutable budget = 4 * gpuSurfMax + 3
    let mutable overlay = false
    let mutable cursor = false
    while command <> 0L do
        if budget = 0 then failwith "draw program overrun"
        budget <- budget - 1
        let op = DrawWire.opcode command
        let sid = DrawWire.index command
        match op with
        // Always the first operation, with nothing beneath it to cut.
        | DrawWire.Clear | DrawWire.ThemeClear when collect && plan &&& CompositWire.background <> 0L -> ()
        | DrawWire.Clear | DrawWire.ThemeClear when not reserve && plan &&& CompositWire.background <> 0L ->
            let color =
                if op = DrawWire.Clear then int command &&& 0xffffff
                else int (Rbt.Renderer.Types.Pixel.fromColor state.Look.Wallpaper.DesktopColor) &&& 0xffffff
            let wallpaper = if op = DrawWire.ThemeClear && alpha then gpuWallpaper state else None
            // On a physical output the fill also records the damage.
            match wallpaper with
            | Some bg when bg.Buf <> noFrozenBuf ->
                if state.Parent.IsNone then
                    Drawing.fill state.Drawing bx by (br - bx) (bb - by) color
                Drawing.copyFrozen state.Drawing bg.Buf 0 bg.Stride 0 0 bx by br bb
            | Some bg ->
                Drawing.fill state.Drawing bx by (br - bx) (bb - by) (int bg.FillColor &&& 0xffffff)
            | None ->
                Drawing.fill state.Drawing bx by (br - bx) (bb - by) color
        | DrawWire.ShellBlit when not reserve && state.Layer.IsSome && state.Parent.IsSome ->
            let layer = Option.get state.Layer
            if collect then
                Slices.occludeOverlay state.Images state.Covered state.Width state.Height
                    (fun target pitch l t r b -> Shell.blit layer state.Width state.Height (kptrOf target) pitch l t r b)
            else
                if layer.Invalid then Slices.forget state.Covered
                Shell.blit layer state.Width state.Height (Option.get state.Parent).Pixels (state.Width * 4) bx by br bb
        | DrawWire.Overlay when not reserve && state.Overlay.IsSome ->
            overlay <- true
        | DrawWire.Cursor when (alpha || reserve) && state.PointerOn && not state.PointerHidden ->
            cursor <- true
        | _ when sid >= gpuSurfMax || granted &&& (1 <<< sid) = 0 || gpuSurfGet state sid 0 = 0 ->
            failwith "invalid draw slot"
        | DrawWire.Chrome when (alpha || reserve) && gpuDecorated state sid ->
            Window.raster (gpuChrome state sid) tile
        | DrawWire.Matte | DrawWire.Copy when not reserve ->
            let x = gpuShownX state sid
            let y = gpuShownY state sid
            let struct (w, h) = gpuShownSize state sid
            let struct (pw, ph) = if op = DrawWire.Copy then gpuBacked state sid w h else struct (w, h)
            let struct (l, t, r, b) = DrawClient.rectangle state.Desktop bx by br bb x y pw ph
            if collect then
                Slices.subtract state.Images l t r b
                if op = DrawWire.Copy then gpuCollectSurface state sid x y l t r b
            elif op = DrawWire.Matte then Drawing.fill state.Drawing l t (r - l) (b - t) (int command &&& 0xffffff)
            elif gpuSurfGet state sid gpuSurfImage = 1 then Drawing.fill state.Drawing l t (r - l) (b - t) 0
            // The parent draws this window. Leave the colour of a Matte. A lease
            // marker is never shown as pixels, whether or not it can be drawn.
            elif sid = gpuSceneSid state || gpuSurfGet state sid gpuSurfLease <> 0 then Drawing.fill state.Drawing l t (r - l) (b - t) 0x11151D
            else
                Drawing.copy state.Drawing (gpuSurfGet state sid 1) (gpuSurfGetK state sid 8)
                    (gpuSurfGet state sid 6) x y l t r b
                gpuInherited state sid false x y l t r b
        | _ -> failwith "invalid draw operation"
        command <- DrawClient.next state.Desktop
    match state.Candidate with
    | Some p when not reserve && gpuVisible state p.Slot ->
        let l = max bx p.X
        let t = max by p.Y
        let r = min br (p.X + p.Width)
        let b = min bb (p.Y + p.Height)
        if l < r && t < b then
            if collect then Slices.subtract state.Images l t r b
            else Drawing.copy state.Drawing p.Image kptrNull (p.Width * 4) p.X p.Y l t r b
    | _ -> ()
    // Shell menus own their hit region even when the caret is underneath.
    if overlay then
        let blit = (Option.get state.Overlay).Blit
        if collect then Slices.occludeOverlay state.Images state.Covered state.Width state.Height blit
        else Drawing.overlay state.Drawing blit bx by br bb
    // The trusted chooser covers everything but the cursor. Like other rasters it
    // needs a pass which can blend, or a reservation of its box for one.
    if alpha || reserve then
        match PasteDesktop.image state.Paste state.Width state.Height with
        | Some (struct (x, y, pixels)) -> tile x y pixels
        | None -> ()
    if cursor then tile state.PointerX state.PointerY state.Cursor

let private gpuDrawBox (state: GpuSurfaceState) preserve bx by br bb =
    gpuExecuteBox state kptrNull false preserve bx by br bb
    state.Composes <- state.Composes + 1

let private gpuPaintBox (state: GpuSurfaceState) x0 y0 x1 y1 =
    gpuDrawBox state false x0 y0 x1 y1


let private gpuInvalidate (state: GpuSurfaceState) decorated x0 y0 x1 y1 =
    let queue = Drawing.canQueue state.Drawing
    let facts =
        (if decorated then DrawWire.Framed else 0) ||| (if queue then DrawWire.CanQueue else 0) |||
        (if state.Parent.IsSome then DrawWire.Hosted else 0)
    let action =
        if state.LookChanged then
            state.LookDamage <- true
            0L
        else DrawClient.call state.Desktop DrawWire.Invalidate facts 0
    if action <> 0L then
        if decorated then
            let struct (left, top, border) = frameInsets ()
            DrawClient.insets state.Desktop left top border
        let struct (l, t, r, b) = DrawClient.clip state.Desktop facts state.Width state.Height x0 y0 x1 y1
        if l < r && t < b then
            match action, state.Parent with
            | DrawWire.Queue, None when queue -> gpuDirtyUnion l t r b
            | DrawWire.PaintNow, None -> gpuPaintBox state l t r b
            | DrawWire.PaintParent, Some parent ->
                gpuPaintBox state l t r b
                parentMarkDirty parent l t r b
            | _ -> failwith "invalid damage target"

let private gpuSurfComposeBox state x0 y0 x1 y1 =
    gpuInvalidate state false x0 y0 x1 y1

let private gpuSurfComposeFrame state decorated x y w h =
    gpuInvalidate state decorated x y (x + w) (y + h)

let private gpuSurfComposeSlot (state: GpuSurfaceState) (s: int) =
    let decorated = gpuDecorated state s
    if decorated && gpuSurfGet state s 0 = 1 && gpuVisible state s then gpuChrome state s |> ignore
    let struct (w, h) = gpuShownSize state s
    gpuSurfComposeFrame state decorated (gpuShownX state s) (gpuShownY state s) w h

let mutable private displaySubmissions = 0L
let mutable private displayLastUs = 0L
let mutable private displayMaxUs = 0L
let displaySubmissionStats () = struct (displaySubmissions, displayLastUs, displayMaxUs)

// BCS cannot blend alpha. Reserve the actual chrome and cursor raster
// extents, including shadows, for software. Each reserved box is painted
// with the full scene so it has the correct underlying windows and z-order.
// The wallpaper is a managed raster too, so visible background reserves the
// whole box. A reservation pass never reports the background; ask separately.
let private gpuAlphaBoxes state boxes x0 y0 x1 y1 =
    gpuRegionClear boxes
    if (gpuWallpaper state).IsSome &&
       Server.paint state.Desktop state.Hidden 0 x0 y0 x1 y1 &&& CompositWire.background <> 0L then
        gpuRegionAdd boxes x0 y0 x1 y1
    else gpuExecuteBox state boxes false false x0 y0 x1 y1

let private gpuHasImages (state: GpuSurfaceState) =
    let mutable found = false
    for sid = 0 to gpuSurfMax - 1 do
        if gpuSurfGet state sid 0 = 1 &&
           (gpuSurfGet state sid gpuSurfImage = 1 ||
            (state.Inherited.[sid].Length > 0 && not (gpuChildPainted state.Children.[sid]))) then found <- true
    found

// Always replay the whole desktop. The device uploads all of it, which also
// repaints the placeholders of images outside the current damage.
let private gpuCollectSlices (state: GpuSurfaceState) =
    Slices.clear state.Images
    if gpuSceneSid state >= 0 || gpuHasImages state then
        gpuExecuteBox state kptrNull true false 0 0 state.Width state.Height

let private gpuRepaintAll (state: GpuSurfaceState) =
    gpuPaintBox state 0 0 state.Width state.Height
    match state.Parent with
    | Some p -> parentMarkDirty p 0 0 state.Width state.Height
    | None -> gpuMarkDirty 0 0 state.Width state.Height

// Drop the images of visible children which have pixels too: those the device
// revoked, or after a lost fragment all that have slices. The CPU paints these
// children until their next content. True if any changed, so the desktop needs a
// repaint.
let private gpuDropImages (state: GpuSurfaceState) lost =
    let mutable dropped = false
    for sid = 0 to gpuSurfMax - 1 do
        match state.Children.[sid] with
        | Some child when child.ChildImage <> 0 ->
            match child.ChildSource with
            | FrozenPixels _ when ((lost && state.Inherited.[sid].Length > 0) ||
                                   not (vgpuImageFits child.ChildImage child.ChildW child.ChildH)) && gpuVisible state sid ->
                let image = child.ChildImage
                child.ChildImage <- 0
                gpuReleaseImage image
                dropped <- true
            | _ -> ()
        | _ -> ()
    dropped

// A lost fragment would show its matte. Paint the applications which have pixels
// into the desktop then, and collect once more, for the images which have none.
// A direct front revoked meanwhile keeps its reference until the loop waits again,
// so no slice here can name a released image.
let private gpuCollectImages (state: GpuSurfaceState) =
    gpuCollectSlices state
    if gpuDropImages state (Slices.overflowed state.Images) then
        gpuRepaintAll state
        gpuCollectSlices state
    Slices.count state.Images

let private gpuDirect (state: GpuSurfaceState) sid = gpuSurfGet state sid 0 = 1 && gpuSurfGet state sid gpuSurfImage = 1

// Call before the first check of an image which may become a direct front. A
// revocation after that check then always fires. An older sample only fires early,
// so later images share it.
let private gpuWatchImages (state: GpuSurfaceState) =
    match state.ImageWatch with
    | Never -> state.ImageWatch <- vgpuImageRevocations ()
    | _ -> ()

// The interest ends with the last direct front.
let private gpuUnwatchImages (state: GpuSurfaceState) =
    let mutable direct = false
    for sid = 0 to gpuSurfMax - 1 do
        if gpuDirect state sid then direct <- true
    if not direct then state.ImageWatch <- Never

// The device revoked an image, perhaps of another desktop. Drop the direct fronts
// which it no longer accepts, even of hidden windows. Such a window has no content
// until its next frame. Only a drop asks for a repaint, which the work step of this
// wake flushes. Sample first: a revocation during the checks fires again.
let private gpuImagesRevoked (state: GpuSurfaceState) =
    state.ImageWatch <- vgpuImageRevocations ()
    let mutable dropped = false
    for sid = 0 to gpuSurfMax - 1 do
        if gpuDirect state sid then
            let image = gpuSurfGet state sid 1
            if not (vgpuImageFits image (gpuSurfGet state sid gpuSurfBufW) (gpuSurfGet state sid gpuSurfBufH)) then
                // Without the flag a token would be read as pixels, so clear both first.
                gpuSurfSet state sid 1 0
                gpuSurfSet state sid gpuSurfImage 0
                gpuProject state sid
                gpuReleaseImage image
                dropped <- true
    gpuUnwatchImages state
    if dropped then Server.request state.Desktop

// Bytes of a frame layered with this window, or 0 if that exceeds the wire limit.
let private gpuSceneBytes (state: GpuSurfaceState) sid =
    renderSceneBytes state.Width state.Height (gpuSurfGet state sid gpuSurfBufW) (gpuSurfGet state sid gpuSurfBufH)

// The lease key a window shows, if this desktop delegated the lease to the owner of
// that window and still keeps it at this size. Otherwise 0.
let private gpuLeaseKey (state: GpuSurfaceState) sid =
    if sid < 0 || gpuSurfGet state sid 0 <> 1 || gpuSurfGet state sid gpuSurfWindow <> 1 then 0
    else
        let key = gpuSurfGet state sid gpuSurfLease
        let owner = gpuSurfGet state sid 7
        if key <= 0 || owner <= 0 then 0
        else
            match state.Clients.[owner - 1].Port.RenderApp with
            | Some app when RenderGuest.holds app key (gpuSurfGet state sid gpuSurfBufW) (gpuSurfGet state sid gpuSurfBufH) -> key
            | _ -> 0

let private gpuLeaseFits (state: GpuSurfaceState) sid =
    gpuLeaseKey state sid > 0 && gpuHeaderSceneBytes state.Width state.Height > 0

// Read the claim once, when the buffer is shown. Without a delegation the same
// bytes are ordinary pixels.
let private gpuReadLease (state: GpuSurfaceState) sid image buf stride =
    let owner = gpuSurfGet state sid 7
    if image <> 0 || owner <= 0 || gpuSurfGet state sid gpuSurfWindow <> 1 ||
       state.Clients.[owner - 1].Port.RenderApp.IsNone then 0
    else RenderGuest.marker buf stride (gpuSurfGet state sid gpuSurfBufW) (gpuSurfGet state sid gpuSurfBufH)

// Ordinary pixels of a window that fit behind the base. A buffer with slices of its
// own is not complete.
let private gpuSceneFits (state: GpuSurfaceState) sid =
    if sid < 0 || gpuSurfGet state sid 0 <> 1 || gpuSurfGet state sid gpuSurfWindow <> 1 ||
       gpuSurfGet state sid gpuSurfLease <> 0 || state.Inherited.[sid].Length > 0 ||
       gpuSurfGet state sid gpuSurfImage <> 0 || not (kIsNull (gpuSurfGetK state sid 8)) then false
    else
        let buf = gpuSurfGet state sid 1
        let w = gpuSurfGet state sid gpuSurfBufW
        let h = gpuSurfGet state sid gpuSurfBufH
        buf <> 0 && not (Drawing.isImage buf) && gpuSceneBytes state sid > 0 &&
        fits (bufCap buf) (gpuSurfGet state sid 6) w h

// Choose the layered window before a frame is painted, and keep it while it
// qualifies. The base differs between choices, so a change repaints all of it.
// GPU images already use the slices; such a scene stays flat. A visible window that
// shows a lease comes before those with pixels, because only the parent can draw it.
// A hidden choice is kept too, so that the parent need not get its content again.
let private gpuChooseScene (state: GpuSurfaceState) =
    match state.Parent with
    // Nothing repaints until a changed look is adopted.
    | Some p when p.Layered && not state.LookChanged ->
        let mutable sid = -1
        if deadlinePassed p.SceneRetry && not (gpuHasImages state) then
            if gpuLeaseFits state p.SceneSid && gpuVisible state p.SceneSid then sid <- p.SceneSid
            else
                let mutable i = 0
                while sid < 0 && i < gpuSurfMax do
                    if gpuLeaseFits state i && gpuVisible state i then sid <- i
                    i <- i + 1
            if sid >= 0 then ()
            elif gpuLeaseFits state p.SceneSid || gpuSceneFits state p.SceneSid then sid <- p.SceneSid
            else
                let mutable i = 0
                while sid < 0 && i < gpuSurfMax do
                    if gpuSceneFits state i then sid <- i
                    i <- i + 1
        if sid <> p.SceneSid then
            p.SceneSid <- sid
            Server.request state.Desktop
    | _ -> ()

// Slices for the parent, and the application's content if the frame is layered.
// The set may have lost a fragment, which would leave its matte visible, and there
// may be no memory for the application. Paint the window into the base then, and
// stay flat for a while. Images of other windows still go to the parent.
// Without any slice the base is complete. Only place content then which the parent
// already holds, so that it can be revealed again without another copy.
let private gpuCollectScene (state: GpuSurfaceState) (p: ParentSurface) =
    let count = gpuCollectImages state
    let sid = p.SceneSid
    if sid < 0 then None
    else
        let lost = Slices.overflowed state.Images
        let show = kRd64 state.Surfaces (gpuSurfOff sid gpuSurfSceneShow)
        let held = show > 0L && show = p.SceneAccepted
        let key = if gpuLeaseFits state sid then gpuLeaseKey state sid else 0
        let bytes = if held || key > 0 then gpuHeaderSceneBytes state.Width state.Height else gpuSceneBytes state sid
        if (count > 0 || held) && not lost && (key > 0 || gpuSceneFits state sid) && not (gpuHasImages state) &&
           p.EnsureScene p.Dirty bytes then
            let content =
                if held then SceneHeld
                elif key > 0 then SceneLease key
                else ScenePixels (gpuSurfGet state sid 1, gpuSurfGet state sid 6)
            Some { Content = content; SceneShow = show; SceneBytes = bytes
                   SceneW = gpuSurfGet state sid gpuSurfBufW; SceneH = gpuSurfGet state sid gpuSurfBufH }
        elif count = 0 && not lost then None
        else
            p.SceneSid <- -1
            p.SceneRetry <- deadlineInMs 1000L<ms>
            gpuRepaintAll state
            gpuCollectSlices state
            None

let private gpuPresentDisplay (state: GpuSurfaceState) =
    // The driver recovers from a failure with a CPU upload, whose completion
    // wakes this loop. Do not retry the same scene before its deadline.
    let waiting = state.ImageFailures > 0 && state.Composes = state.ImageComposes && not (deadlinePassed state.ImageRetry)
    let count = if waiting then 0 else gpuCollectImages state
    if waiting then false
    elif count > 0 then
        if vgpuComposeImages (Slices.pack state.Images) count = 1 then
            gpuDirtyClear ()
            state.ImagesShown <- true
            state.ImageFailures <- 0
            state.ImageRetry <- deadlineNever
            true
        else
            // Keep the damage. New drawing retries at once, and an otherwise
            // idle display wakes itself after 16 ms, backing off to a second.
            state.ImageComposes <- state.Composes
            state.ImageRetry <- deadlineInMs (int64 (16 <<< state.ImageFailures) * 1L<ms>)
            state.ImageFailures <- min 6 (state.ImageFailures + 1)
            false
    else
        state.ImageFailures <- 0
        state.ImageRetry <- deadlineNever
        if state.ImagesShown then
            // Damage survives a failed present, so mark the screen only once.
            state.ImagesShown <- false
            gpuMarkDirty 0 0 state.Width state.Height
        Drawing.present state.Drawing (gpuPaintBox state) (gpuAlphaBoxes state) = 1

// Held launches whose content is in the frame just submitted. Painting is
// skipped while a changed look waits, so such a frame may lack it.
let private gpuPrismSent (state: GpuSurfaceState) =
    let p = state.Prism
    p.LaunchSent <- 0
    if p.LaunchHeld <> 0 && not state.LookChanged then
        for sid = 0 to gpuSurfMax - 1 do
            let bit = 1 <<< sid
            if p.LaunchHeld &&& bit <> 0 && gpuSurfGet state sid 1 <> 0 && gpuVisible state sid then
                p.LaunchSent <- p.LaunchSent ||| bit

let private gpuPrismUnhold (p: PrismOutput) sid =
    p.LaunchHeld <- p.LaunchHeld &&& ~~~(1 <<< sid)
    p.LaunchSent <- p.LaunchSent &&& ~~~(1 <<< sid)
let private gpuPrismUnretain (p: PrismOutput) sid = p.Retained <- p.Retained &&& ~~~(1 <<< sid)

let private gpuSurfFlushDirty (state: GpuSurfaceState) =
    gpuChooseScene state
    match DrawClient.call state.Desktop DrawWire.StartFlush 0 0 with
    | DrawWire.PaintNow -> gpuSurfComposeBox state 0 0 state.Width state.Height
    | 0L -> ()
    | _ -> failwith "invalid frame start"
    let dirty =
        match state.Parent with
        | Some p -> p.Open && gpuRegionCount p.Dirty > 0
        | None -> gpuDirtyAny = 1
    let facts = (if state.Parent.IsSome then DrawWire.Hosted else 0) ||| (if dirty then DrawWire.Dirty else 0)
    let now = if dirty then nowUs () else 0L<us>
    match DrawClient.call state.Desktop DrawWire.Submit facts (int now), state.Parent with
    | 0L, _ -> ()
    | DrawWire.PresentParent, Some p when dirty ->
        let scene = gpuCollectScene state p
        match p.Present p.Serial p.Dirty state.Images scene with
        | None ->
            p.SceneSubmitted <- (match scene with Some frame -> frame.SceneShow | None -> 0L)
            FrameClient.notify state.Desktop (int64 now) FrameWire.Submitted |> ignore
            // Painting skipped for a changed look may have been the chooser's.
            if not state.LookDamage then PasteDesktop.submitted state.Paste
            gpuPrismSent state
            gpuRegionClear p.Dirty
        | Some event ->
            FrameClient.notify state.Desktop (int64 now) FrameWire.Blocked |> ignore
            p.Blocked <- event
    | DrawWire.PresentDisplay, None when dirty ->
        if gpuPresentDisplay state then
            if not state.LookDamage then
                PasteDesktop.submitted state.Paste
                PasteDesktop.replied state.Paste true
            let elapsed = int64 (nowUs () - now)
            displayLastUs <- elapsed
            displayMaxUs <- max displayMaxUs elapsed
            displaySubmissions <- displaySubmissions + 1L
    | _ -> failwith "invalid presentation target"
    if dirty then state.MaxSubmitUs <- max state.MaxSubmitUs (int64 (nowUs () - now))
    Server.finishFrame state.Desktop

let private gpuSurfOk (state: GpuSurfaceState) (sid: int) = if sid >= 0 && sid < gpuSurfMax && gpuSurfGet state sid 0 = 1 then 1 else 0
// Owner 0 is the host log surface; client owners are assigned by the provider lane.
let private gpuSurfMine (state: GpuSurfaceState) (sid: int) (owner: int) = if gpuSurfOk state sid = 1 && gpuSurfGet state sid 7 = owner then 1 else 0

let private gpuSurfToken (state: GpuSurfaceState) sid =
    if sid < 0 then -1 else LeaseClient.token state.Desktop sid

// A surface token is relative to the lane and generation, not authority
// to select a slot. Old events and commands cannot name a replacement.
let private gpuSurfResolve state owner token window =
    let sid = LeaseWire.slot token
    if token >= 0 && gpuSurfMine state sid owner = 1 && gpuSurfGet state sid gpuSurfWindow = window &&
       LeaseClient.resolve state.Desktop token = sid then sid
    else -1

let private gpuSurfRelease (state: GpuSurfaceState) (h: int) =
    if h <> 0 then
        let image = Drawing.isImage h
        bufRelease h
        if image then vgpuReapImages ()
        state.Released <- state.Released + 1

let private gpuPanelDamage state (panel: CandidatePanel) =
    gpuSurfComposeFrame state false panel.X panel.Y panel.Width panel.Height

let private gpuDismissPanel (state: GpuSurfaceState) sid =
    match state.Candidate with
    | Some panel when panel.Slot = sid ->
        state.Candidate <- None
        gpuPanelDamage state panel
        gpuSurfRelease state panel.Image
    | _ -> ()

// The widget already reports the full height of the composition. Resizing
// its top-level window must not change the distance to the candidates.
let private gpuPanelGap = 6

// On-screen rows above and below the composition, before any gap.
let private gpuPanelAbove (state: GpuSurfaceState) (sid: int) (caret: int64) : int =
    max 0 (min state.Height (gpuShownY state sid + WindowWire.y caret))

let private gpuPanelBelow (state: GpuSurfaceState) (sid: int) (caret: int64) : int =
    let bottom = gpuShownY state sid + WindowWire.y caret + WindowWire.height caret
    max 0 (min state.Height (state.Height - bottom))

let private gpuPlacePanel (state: GpuSurfaceState) (panel: CandidatePanel) =
    let w = panel.Width
    let h = panel.Height
    let x = gpuShownX state panel.Slot + WindowWire.x panel.Caret
    let above = gpuPanelAbove state panel.Slot panel.Caret
    let below = gpuPanelBelow state panel.Slot panel.Caret
    let gap = gpuPanelGap
    let lastX = max 0 (state.Width - w)
    let lastY = max 0 (state.Height - h)
    panel.X <- max 0 (min x lastX)
    if h + gap <= below then panel.Y <- state.Height - below + gap
    elif h + gap <= above then panel.Y <- above - gap - h
    // A tight fit keeps whatever gap is left by using the screen edge.
    elif h <= below && below >= above then panel.Y <- lastY
    elif h <= above then panel.Y <- 0
    elif h <= below then panel.Y <- lastY
    else
        // Neither side is tall enough: sit beside the composition if possible,
        // otherwise overlap it as little as the screen allows.
        let right = max 0 (x + WindowWire.width panel.Caret)
        let left = min state.Width x
        if right + w <= state.Width then
            panel.X <- min lastX (right + gap)
            panel.Y <- min above lastY
        elif left >= w then
            panel.X <- max 0 (left - gap - w)
            panel.Y <- min above lastY
        else panel.Y <- (if below >= above then lastY else 0)

let private gpuMovePanel state sid =
    match state.Candidate with
    | Some panel when panel.Slot = sid ->
        let x = panel.X
        let y = panel.Y
        gpuPlacePanel state panel
        if x <> panel.X || y <> panel.Y then
            gpuSurfComposeFrame state false x y panel.Width panel.Height
            gpuPanelDamage state panel
    | _ -> ()

// A slot's next occupant must not inherit its tile, float bounds or motion.
let private gpuPrismForget (state: GpuSurfaceState) sid =
    let p = state.Prism
    p.Live <- p.Live &&& ~~~(1 <<< sid)
    p.Moving <- p.Moving &&& ~~~(1 <<< sid)
    p.ConfigHeld <- p.ConfigHeld &&& ~~~(1 <<< sid)
    gpuPrismUnretain p sid
    gpuPrismUnhold p sid
    p.Identity.[sid] <- p.Identity.[sid] + 1
    p.Windows.[sid] <- PrismLayout.createWindow ()
    PrismMotion.reset p.Motions.[sid]
    if p.ClickSid = sid then p.ClickSid <- -1
    p.Reflow <- true

let private gpuSurfCreate (state: GpuSurfaceState) (owner: int) (x: int) (y: int) (w: int) (h: int) =
    let sid =
        if w > 0 && h > 0 && w <= bufMaxBytes / 4 / h then LeaseClient.allocate state.Desktop
        else -1
    if sid >= 0 && sid < gpuSurfMax && gpuSurfGet state sid 0 = 0 then
        kZero (kAdd state.Surfaces (gpuSurfOff sid 0)) 256<bytes>
        gpuSurfSet state sid 0 1
        gpuSurfSet state sid 2 (gpuClamp x (-w) state.Width)
        gpuSurfSet state sid 3 (gpuClamp y (-h) state.Height)
        gpuSurfSet state sid 4 w
        gpuSurfSet state sid 5 h
        gpuSurfSet state sid 6 (w * 4)
        gpuSurfSet state sid 7 owner
        gpuPrismForget state sid
        state.Titles.[sid] <- ""
        WM.map state.Desktop sid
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
// With defer, a physical output leaves the flush to the loop, so that the client
// gets its reply first: PlanWork always follows Serve in the same turn, and there
// flushes any damage. A hosted output may have to wait for its parent, so it always
// flushes here. Takes over the references of layers, or of an attached child, whose
// visible parts the layers are then.
let private gpuSurfShowWith (state: GpuSurfaceState) defer image layers change sid buf stride dx dy dw dh regions =
    let started = nowUs ()
    let old = gpuSurfGet state sid 1
    let oldLayers = state.Inherited.[sid]
    let oldChild = state.Children.[sid]
    let child =
        match change with
        | DetachChild -> None
        | KeepChild -> oldChild
        | AttachChild next -> Some next
    // Outside the damage, the desktop has a matte beneath a GPU image, but the
    // application itself where the CPU painted it.
    let changed =
        old = 0 || gpuSurfGet state sid gpuSurfAwaitFrame = 1 || gpuSurfGet state sid gpuSurfImage <> image ||
        gpuRetained state sid || oldChild.IsSome <> child.IsSome || gpuChildPainted oldChild <> gpuChildPainted child
    // This frame fills the whole target. End the clipping before the projection and
    // damage below, whose full frame covers the smaller one and its shadow.
    gpuPrismUnretain state.Prism sid
    let full = changed || (dw = 0 && kIsNull regions)
    gpuSurfSet state sid gpuSurfAwaitFrame 0
    let direct = gpuDirect state sid
    gpuSurfSet state sid gpuSurfImage image
    if direct && image = 0 then gpuUnwatchImages state
    // Before any painting or flush below, which already depends on these.
    state.Inherited.[sid] <- layers
    state.Children.[sid] <- child
    match state.Parent with
    | Some p ->
        // One serial for all slots of this output, even if a buffer comes again.
        p.SceneShows <- p.SceneShows + 1L
        kWr64 state.Surfaces (gpuSurfOff sid gpuSurfSceneShow) p.SceneShows
    | None -> ()
    gpuSurfSet state sid 1 buf
    gpuSurfSet state sid 6 stride
    let w = gpuSurfGet state sid 4
    let h = gpuSurfGet state sid 5
    if not (gpuFixedProjection state sid) then
        gpuSurfSet state sid gpuSurfBufW w
        gpuSurfSet state sid gpuSurfBufH h
    gpuSurfSet state sid gpuSurfLease (gpuReadLease state sid image buf stride)
    if changed then gpuProject state sid
    if full then gpuSurfComposeSlot state sid
    elif not (kIsNull regions) then
        let x = gpuShownX state sid
        let y = gpuShownY state sid
        for i = 0 to gpuRegionCount regions - 1 do
            let struct (x0, y0, x1, y1) = gpuRegionBox regions i
            if x0 < w && y0 < h then
                gpuSurfComposeBox state (x + x0) (y + y0) (x + gpuMin w x1) (y + gpuMin h y1)
    elif dx < w && dy < h then
        let x = gpuShownX state sid + dx
        let y = gpuShownY state sid + dy
        gpuSurfComposeBox state x y (x + gpuMin dw (w - dx)) (y + gpuMin dh (h - dy))
    state.MaxPaintUs <- max state.MaxPaintUs (int64 (nowUs () - started))
    if not defer || state.Parent.IsSome then gpuSurfFlushDirty state
    gpuSurfRelease state old
    match oldChild, change with
    | None, _ -> FrameLayers.release oldLayers
    | Some _, KeepChild -> ()
    | Some previous, _ -> gpuReleaseChild previous

let private gpuSurfShow state sid buf stride dx dy dw dh regions =
    gpuSurfShowWith state false 0 [||] DetachChild sid buf stride dx dy dw dh regions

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
        1
    elif fence <> 0 && gpuFenceError fence <> 0 then
        gpuSurfSet state sid gpuSurfAwaitFrame 1
        0
    else
        gpuSurfShow state sid buf stride dx dy dw dh kptrNull
        1

// Snapshot before reading any breadcrumb so concurrent publications remain
// observable when the compositor rearms its wait.
let private gpuSurfPromote (state: GpuSurfaceState) =
    state.FenceEpoch <- gpuFenceEpoch ()
    let mutable mask = state.FenceMask
    while mask <> 0 do
        let s = gpuFirstSlot mask
        mask <- mask &&& (mask - 1)
        let fence = gpuSurfGet state s 10
        let signaled = gpuFenceSignaled fence = 1
        if signaled && gpuFenceError fence <> 0 then
            gpuSurfCancelPending state s
            gpuSurfSet state s gpuSurfAwaitFrame 1
        elif signaled then
            let pend = gpuSurfGet state s 9
            state.FenceMask <- state.FenceMask &&& ~~~(1 <<< s)
            gpuSurfSet state s 9 0
            gpuSurfShow state s pend (gpuSurfGet state s 11) (gpuSurfGet state s gpuSurfDamageX) (gpuSurfGet state s gpuSurfDamageY)
                (gpuSurfGet state s gpuSurfDamageW) (gpuSurfGet state s gpuSurfDamageH) kptrNull
        elif deadlinePassed (kRdDeadline state.Surfaces (gpuSurfOff s gpuSurfFenceDeadline)) then
            gpuSurfCancelPending state s
            gpuSurfSet state s gpuSurfAwaitFrame 1

// Ordinary pixels only. An image token's page could pass for a tiny window.
let private gpuSurfFits buf stride w h =
    buf <> 0 && not (Drawing.isImage buf) && fits (bufCap buf) stride w h

let private gpuSurfPresent (state: GpuSurfaceState) (owner: int) (sid: int) (buf: int) (stride0: int) (fence: int) =
    if gpuSurfMine state sid owner = 0 || (state.Parent.IsSome && fence <> 0) then
        gpuSurfRelease state buf
        0
    else
        // The grant, which for a fixed projection is not the viewport.
        let struct (w, h) = gpuBufferSize state sid
        let stride = if stride0 > 0 then stride0 else w * 4
        if not (gpuSurfFits buf stride w h) then
            gpuSurfRelease state buf
            0
        else
            let rc = gpuSurfSubmit state sid buf stride fence 0 0 0 0
            if rc = 0 then gpuSurfRelease state buf
            rc

let private gpuSurfMove (state: GpuSurfaceState) (owner: int) (sid: int) (nx: int) (ny: int) =
    if gpuSurfMine state sid owner = 0 then 0
    else
    let ox = gpuSurfGet state sid 2
    let oy = gpuSurfGet state sid 3
    let w = gpuSurfGet state sid 4
    let h = gpuSurfGet state sid 5
    gpuSurfSet state sid 2 (gpuClamp nx (-w) state.Width)
    gpuSurfSet state sid 3 (gpuClamp ny (-h) state.Height)
    gpuProject state sid
    gpuSurfComposeFrame state (gpuDecorated state sid) ox oy w h
    gpuSurfComposeSlot state sid
    gpuSurfFlushDirty state
    1

// Remove a surface whoever owns it (destroy request, client reaping).
let private gpuSurfDrop (state: GpuSurfaceState) (sid: int) =
    state.Relative <- RelativePointer.revokeSlot sid state.Relative
    gpuSurfCancelPending state sid
    let old = gpuSurfGet state sid 1
    let oldLayers = state.Inherited.[sid]
    let oldChild = state.Children.[sid]
    state.Inherited.[sid] <- [||]
    state.Children.[sid] <- None
    WM.remove state.Desktop sid

    state.Hidden <- state.Hidden &&& ~~~(1 <<< sid)
    state.WindowsChanged <- true
    Option.iter (fun (chrome: DesktopHost.Chrome) -> chrome.Nodes.[sid] <- None) state.Chrome
    let direct = gpuDirect state sid
    gpuSurfSet state sid 0 0
    gpuSurfSet state sid 1 0
    gpuSurfSet state sid gpuSurfImage 0
    if direct then gpuUnwatchImages state
    state.Titles.[sid] <- ""
    LeaseClient.release state.Desktop sid
    gpuSurfComposeSlot state sid
    gpuPrismForget state sid
    gpuSurfFlushDirty state
    gpuSurfRelease state old
    match oldChild with
    | Some child -> gpuReleaseChild child
    | None -> FrameLayers.release oldLayers
    1

let private gpuSurfDestroy (state: GpuSurfaceState) (owner: int) (sid: int) =
    if gpuSurfMine state sid owner = 0 then 0 else gpuSurfDrop state sid


// Panic rendering must not follow the temporary console drawing target.
let mutable gpuScanAddr : KPtr = kptrNull
let mutable gpuScanStride = 0
let mutable gpuScanW = 0
let mutable gpuScanH = 0

let private gpuTypedMsg payload length size hdr =
    length = size && compMsgOk payload hdr = 1

let private gpuEventRing (state: GpuSurfaceState) sid =
    let owner = gpuSurfGet state sid 7
    if owner > 0 then state.Clients.[owner - 1].Port.Output else 0L<sendendpoint>

// Input sessions and candidate panels need the composer's grant. A client cannot
// ask for either, whatever flags its window has.
let private gpuHasAdapter (state: GpuSurfaceState) sid =
    let owner = gpuSurfGet state sid 7
    owner > 0 && state.Clients.[owner - 1].Port.CanPresentCandidates

let private gpuEventTarget (state: GpuSurfaceState) sid : DeliveryClient.Target =
    { Output = gpuEventRing state sid; Scratch = kAdd state.Surfaces 4032<bytes>
      Desktop = state.Desktop; Slot = sid
      InputSource = if gpuHasAdapter state sid then SourceSeat.current state.InputSeat else -1
      SourceLease = SourceSeat.lease state.InputSeat }

let private gpuFocusReady state sid = DeliveryWire.focusReady (gpuSurfGet state sid gpuSurfDelivery)
let private gpuConfigPending state sid = DeliveryWire.configuring (gpuSurfGet state sid gpuSurfDelivery)
// By the pointer or a contact. The pointer holds one window, each contact its own.
let private gpuDragged (state: GpuSurfaceState) sid = sid = state.DragSid || TouchSeat.dragging state.Touch sid
let private gpuResizing (state: GpuSurfaceState) sid =
    (sid = state.DragSid && state.DragEdges <> 0u) || TouchSeat.resizing state.Touch sid
// A resize drag or a layout glide withholds CONFIGURE, and no other event.
let private gpuConfigDeferred (state: GpuSurfaceState) sid =
    gpuResizing state sid || state.Prism.ConfigHeld &&& (1 <<< sid) <> 0

let private gpuDeliverControl (state: GpuSurfaceState) sid op arg =
    let resizing = gpuConfigDeferred state sid
    let reply = DeliveryClient.control state.Desktop sid resizing op arg
    let snapshot =
        if DeliveryWire.plan reply = 0 then DeliveryWire.status reply
        else
            let target = gpuEventTarget state sid
            if not resizing && DeliveryWire.configuring (DeliveryWire.status reply) then
                let struct (w, h) = gpuBufferSize state sid
                let states = (if sid = WM.focused state.Desktop then COMP_ST_FOCUSED else 0) |||
                             (if gpuSurfGet state sid gpuSurfFull <> 0 then COMP_ST_MAXIMIZED else 0)
                DeliveryClient.deliver target reply w h states
            else DeliveryClient.deliver target reply 0 0 0
    gpuSurfSet state sid gpuSurfDelivery snapshot

let private gpuEventControl state sid = gpuDeliverControl state sid DeliveryWire.Retry 0

// End a glide's hold and send the latest grant. If the client has no room, the
// ordinary writable wait retries.
let private gpuFlushConfigure (state: GpuSurfaceState) sid =
    let p = state.Prism
    let bit = 1 <<< sid
    if p.ConfigHeld &&& bit <> 0 then
        p.ConfigHeld <- p.ConfigHeld &&& ~~~bit
        if gpuConfigPending state sid then gpuEventControl state sid

// Every transition revokes the clipboard first, even one back to the same window.
// Then only the client which owns the focused surface gets it.
let private gpuPasteFocus (state: GpuSurfaceState) sid active =
    for client in state.Clients do Option.iter (gpuPasteLeave state.Paste) client.Paste
    let owner = if active then gpuSurfGet state sid 7 else 0
    if owner > 0 then
        let client = state.Clients.[owner - 1]
        match client.Paste with
        | Some s when not client.Retired && s.Access.Client.IsSome && not (PasteWire.closed s.Server) ->
            PasteWire.invalidate s.Server
            PasteDesktop.focus state.Paste s.Binding sid
            s.Access.Slot <- sid
        | _ -> ()

let private gpuQueueFocus state sid focused =
    let active = focused && (match state.Parent with None -> true | Some p -> p.Focused)
    gpuPasteFocus state sid active
    // Any focus transition ends capture, including one caused by the parent.
    state.Relative <- RelativePointer.revoke state.Relative
    // Either way the previous input session is over.
    if active && gpuHasAdapter state sid then SourceSeat.grant state.InputSeat (int64 (cycles ()))
    else SourceSeat.revoke state.InputSeat
    if not active then gpuDismissPanel state sid
    gpuDeliverControl state sid (if active then DeliveryWire.FocusIn else DeliveryWire.FocusOut) 0
let private gpuQueueConfigure state sid =
    gpuDeliverControl state sid DeliveryWire.Configure (gpuSurfGet state sid gpuSurfSerial)

// ---- Touch: ending a contact ----

let private gpuTouchSend (state: GpuSurfaceState) index phase stamp =
    let c = TouchSeat.contact state.Touch index
    DeliveryClient.touch (gpuEventTarget state c.Surface) c.Token c.Id phase c.X c.Y stamp

// Clients let go of everything when they lose the focus. Both records are
// retried until the window has room for them.
let private gpuTouchResetFocus (state: GpuSurfaceState) sid =
    if sid = WM.focused state.Desktop then
        gpuQueueFocus state sid false
        if (match state.Parent with None -> true | Some p -> p.Focused) then gpuQueueFocus state sid true

// The panel lets go of its press without an action.
let private gpuPanelLetGo (state: GpuSurfaceState) =
    match state.Layer, state.Overlay with
    | Some layer, _ -> Shell.dismiss layer
    | None, Some ov ->
        // Leaving a popup gives up its held button. The next tick repaints.
        ov.Move (-1) (-1) |> ignore
        ov.Button (-1) (-1) false |> ignore
    | None, None -> ()

// End a contact at its last position. The entry is given up before anyone is
// told, so that nothing which follows can end it twice.
let private gpuTouchFinish (state: GpuSurfaceState) index phase stamp =
    let c = TouchSeat.contact state.Touch index
    if c.Kind = TouchSeat.Native then
        // Focus means nothing to a nested desktop's contacts, so retry instead.
        if gpuTouchSend state index phase stamp then TouchSeat.release state.Touch index
        else TouchSeat.owe state.Touch index phase stamp
    elif c.Kind = TouchSeat.Primary then
        let sid = c.Surface
        let token = c.Token
        let x = c.X
        let y = c.Y
        TouchSeat.release state.Touch index
        // An unsent focus-out is still ahead and lets go of the button by itself.
        // A window knows no cancel, and a release anywhere could act, so a cancel
        // only resets the focus. So does an UP without room for its release: a
        // release after a reset would be a second one.
        let leaving = (gpuSurfGet state sid gpuSurfDelivery &&& DeliveryWire.FocusOut) <> 0
        if not leaving &&
           (phase = TouchSeat.Cancel ||
            not (DeliveryClient.primary (gpuEventTarget state sid) token x y 0 stamp)) then
            gpuTouchResetFocus state sid
    elif c.Kind = TouchSeat.Panel then
        // Only a cancel comes here.
        TouchSeat.release state.Touch index
        gpuPanelLetGo state
    elif c.Kind = TouchSeat.Chrome then
        // The window rests where the contact left it. Whatever else an UP does is the
        // caller's. A resize withheld its last size from the client until now.
        let sid = c.Surface
        let resized = TouchSeat.edges c.Part <> 0
        if TouchSeat.isDrag c.Part then state.Prism.Kick <- true
        let m = state.Prism.Motions.[sid]
        if c.Moved && m.Live then
            // Motion may not have seen the last position. Hand it over as still held, at
            // the time of the last step: it adds no speed, and a long hold still ends the
            // momentum. A cancel takes hold afresh, which has none.
            if phase = TouchSeat.Cancel then m.Dragging <- false
            PrismMotion.update m m.Time m.Identity (gpuSurfGet state sid 2) (gpuSurfGet state sid 3)
                (gpuSurfGet state sid 4) (gpuSurfGet state sid 5) (m.FocusAxis.Target > 0.0) true false
                state.Prism.Reduced |> ignore
        // The layout passed over a window which was held but never moved.
        if state.Prism.On && TouchSeat.resting state.Touch sid then state.Prism.Reflow <- true
        TouchSeat.release state.Touch index
        if resized && gpuConfigPending state sid then gpuEventControl state sid

// Nobody will release what is held on the panel, by a contact or the pointer.
let private gpuPanelCancel (state: GpuSurfaceState) =
    let index = TouchSeat.primary state.Touch
    if index >= 0 && (TouchSeat.contact state.Touch index).Kind = TouchSeat.Panel then
        gpuTouchFinish state index TouchSeat.Cancel (int64 (cycles ()))
    elif state.PanelLane >= 0 then gpuPanelLetGo state
    state.PanelLane <- -1

let private gpuTouchCancelSurface (state: GpuSurfaceState) sid =
    for i = 0 to TouchSeat.Capacity - 1 do
        if TouchSeat.onSurface state.Touch i sid then
            gpuTouchFinish state i TouchSeat.Cancel (int64 (cycles ()))

// Something else decides where a window goes, or whether it stays maximized.
let private gpuTouchCancelChrome (state: GpuSurfaceState) sid =
    let index = TouchSeat.chrome state.Touch sid
    if index >= 0 then gpuTouchFinish state index TouchSeat.Cancel (int64 (cycles ()))

let private gpuTouchCancelChromes (state: GpuSurfaceState) =
    for sid = 0 to gpuSurfMax - 1 do gpuTouchCancelChrome state sid

// The lane is gone. It will neither lift its contacts nor release the panel.
let private gpuTouchCancelLane (state: GpuSurfaceState) lane =
    for i = 0 to TouchSeat.Capacity - 1 do
        if TouchSeat.onLane state.Touch i lane then
            gpuTouchFinish state i TouchSeat.Cancel (int64 (cycles ()))
    if state.PanelLane = lane then
        state.PanelLane <- -1
        gpuPanelLetGo state

// After hiding windows or changing the workspace.
let private gpuTouchCancelHidden (state: GpuSurfaceState) =
    for sid = 0 to gpuSurfMax - 1 do
        if not (gpuVisible state sid) then gpuTouchCancelSurface state sid

// Send the ends which a nested desktop had no room for. One whose lease has ended
// can never be sent, and would keep the wait for room ready forever.
let private gpuTouchRetry (state: GpuSurfaceState) sid =
    if (TouchSeat.owed state.Touch &&& (1 <<< sid)) <> 0 then
        let token = gpuSurfToken state sid
        for i = 0 to TouchSeat.Capacity - 1 do
            let c = TouchSeat.contact state.Touch i
            if c.Kind = TouchSeat.Owed && c.Surface = sid &&
               (c.Token <> token || gpuTouchSend state i c.Phase c.Stamp) then
                TouchSeat.release state.Touch i

let private gpuQueueClose state sid =
    gpuTouchCancelSurface state sid
    state.Relative <- RelativePointer.revokeSlot sid state.Relative
    // A candidate already queued must not bring the panel back. The session is the
    // focused window's, so closing another one leaves it alone.
    if sid = WM.focused state.Desktop then SourceSeat.revoke state.InputSeat
    gpuDismissPanel state sid
    gpuDeliverControl state sid DeliveryWire.Close 0


let private gpuSetWindowFocus (state: GpuSurfaceState) sid raiseToFront =
    let old = (WM.focused state.Desktop)
    if sid <> old then
        WM.focus state.Desktop sid |> ignore
        state.WindowsChanged <- true
        state.Prism.Kick <- true
        state.GrabSid <- -1
        state.DragSid <- -1
        state.Buttons <- 0
        if old >= 0 then
            gpuQueueFocus state old false
            // The focus-out also ends what a contact pressed there.
            TouchSeat.blur state.Touch old
            gpuSurfComposeSlot state old
        elif not state.ApplicationDesktop then
            // The console saw the modifiers pressed before this focus change.
            let mods = SeatClient.releaseConsole state.Desktop
            for usage = 0xE0 to 0xE7 do
                if (mods &&& (1 <<< (usage - 0xE0))) <> 0 then
                    inputSendKey state.ConsoleOutput 0 usage 0
    // A click or panel activation can raise an already hover-focused window.
    let raiseNow = raiseToFront && sid >= 0 &&
                   (sid <> old || (state.FocusFollowsMouse && WM.item state.Desktop 0 <> sid))
    if raiseNow then
        WM.raiseWindow state.Desktop sid
        state.WindowsChanged <- true

    if sid >= 0 && sid <> old then
        gpuQueueFocus state sid true
    if sid >= 0 && (sid <> old || raiseNow) then gpuSurfComposeSlot state sid

let private gpuWindowFocus state sid = gpuSetWindowFocus state sid true

let private shellCapturesAt (state: GpuSurfaceState) x y =
    match state.Shell with
    | Some _ -> match state.Layer with Some layer -> Shell.captures layer x y | None -> false
    | None -> match state.Overlay with Some ov -> ov.Captures x y | None -> false
let private shellCaptures (state: GpuSurfaceState) y = shellCapturesAt state state.PointerX y

let private gpuWindowHit (state: GpuSurfaceState) px py =
    if shellCapturesAt state px py then -1
    else
        let mutable hits = 0
        for s = 0 to gpuSurfMax - 1 do
            if gpuSurfOk state s = 1 && state.Hidden &&& (1 <<< s) = 0 then
                let inside =
                    if gpuDecorated state s then Window.contains (gpuNode state s) px py
                    else
                        let struct (w, h) = gpuShownSize state s
                        Scene.contains (gpuShownX state s) (gpuShownY state s) w h px py
                if inside then hits <- hits ||| (1 <<< s)
        let s = Server.pick state.Desktop hits
        if s >= 0 && s < gpuSurfMax && hits &&& (1 <<< s) <> 0 && gpuSurfGet state s gpuSurfWindow = 1 then s
        else -1

let private gpuContentAt (state: GpuSurfaceState) sid px py =
    if sid < 0 then false
    else
        let x = gpuShownX state sid
        let y = gpuShownY state sid
        // The margin of a viewport larger than its grant is not the client's.
        let struct (grantW, grantH) = gpuBufferSize state sid
        let struct (w, h) = gpuShownSize state sid
        Composit.ScenePolicy.contains x y (PrismLayout.viewportExtent w grantW)
            (PrismLayout.viewportExtent h grantH) px py
let private gpuWindowContent (state: GpuSurfaceState) sid = gpuContentAt state sid state.PointerX state.PointerY

let private gpuCursorRefresh (state: GpuSurfaceState) () =
    if state.PointerOn then
        let hidden =
            if PasteDesktop.active state.Paste then false
            elif RelativePointer.active state.Relative then true
            else
                let s = if state.GrabSid >= 0 then state.GrabSid else gpuWindowHit state state.PointerX state.PointerY
                s >= 0 && (state.GrabSid >= 0 || gpuWindowContent state s) &&
                (gpuSurfGet state s gpuSurfFlags &&& COMP_F_HIDE_POINTER) <> 0
        if state.PointerHidden <> hidden then
            state.PointerHidden <- hidden
            gpuSurfComposeBox state state.PointerX state.PointerY (state.PointerX + state.Cursor.W) (state.PointerY + state.Cursor.H)

// Repaint all of the desktop when the chooser opens, changes or closes. That also
// absorbs partial damage, so no frame shows only a part of the change.
let private gpuPasteRefresh (state: GpuSurfaceState) =
    if PasteDesktop.refresh state.Paste then
        Server.request state.Desktop
        gpuCursorRefresh state ()

// The chooser follows every key of the seat, also while it is closed: a release
// belongs to whoever got the press.
let private gpuPasteKey (state: GpuSurfaceState) code value mods =
    let consumed = PasteDesktop.key state.Paste code value mods
    if consumed then gpuPasteRefresh state
    consumed

// Once per wake, before damage is judged: expiry, and lanes which have closed.
// True if there were any, so that their events must be withdrawn.
let private gpuPasteWork (state: GpuSurfaceState) =
    let mutable ended = false
    for client in state.Clients do
        match client.Paste with
        | Some s when s.Access.Client.IsSome && PasteWire.closed s.Server ->
            gpuPasteClose state.Paste s
            ended <- true
        | _ -> ()
    gpuPasteRefresh state
    ended

// An idle desktop reads no clock here. A lapsed lease ends before the input
// that found it is routed, so that input reaches the desktop as usual.
let private gpuRelativeCaptured (state: GpuSurfaceState) =
    if not (RelativePointer.active state.Relative) then false
    else
        state.Relative <- RelativePointer.expire (int64 (nowUs ())) state.Relative
        if RelativePointer.active state.Relative then true
        else
            gpuCursorRefresh state ()
            false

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

let private gpuTopInset (state: GpuSurfaceState) =
    match state.Layer with
    | Some layer -> Shell.reservedTop layer
    | None -> match state.Overlay with Some ov -> ov.TopInset () | None -> 0

let private gpuWindowLimits (state: GpuSurfaceState) flags =
    contentLimits state.Width state.Height (gpuTopInset state) state.Prism.On flags

let private gpuWindowFacts (state: GpuSurfaceState) flags marked =
    (if flags &&& COMP_F_DECORATED <> 0 then CompositWire.Framed else 0) |||
    (if gpuDesktopNegotiatesSize state flags then CompositWire.Negotiated else 0) |||
    (if state.ApplicationDesktop then CompositWire.Desktop else 0) |||
    (if marked then CompositWire.Marked else 0)

// Check the proposed box against the host's actual work area before touching
// a grant, the scanout or any configure serial. Avoid x + w overflow.
let private gpuWindowFits (state: GpuSurfaceState) (struct (lx, ly, mw, mh)) marked mode x y w h =
    w > 0 && h > 0 &&
    (if mode = 1 then not marked && x = 0 && y = 0 && w <= state.Width && h <= state.Height
     else (mode = 0 || mode = 2) && x >= lx && y >= ly && w <= mw && h <= mh &&
          x - lx <= mw - w && y - ly <= mh - h)

// A dragged window is painted where the pointer or contact put it, with no lag. A
// contact which has not moved yet has put it nowhere.
let private gpuFollowDrag (state: GpuSurfaceState) sid x y =
    if gpuDragged state sid && gpuLive state sid && not (TouchSeat.resting state.Touch sid) then
        state.Prism.ShownX.[sid] <- x
        state.Prism.ShownY.[sid] <- y

// Private to the compositor: the client keeps its serial, frames, input method
// and pointer capture, and is told nothing.
let private gpuApplyMove (state: GpuSurfaceState) sid nx ny =
    let struct (w, h) = gpuShownSize state sid
    if nx <> gpuSurfGet state sid 2 || ny <> gpuSurfGet state sid 3 then
        let x = gpuShownX state sid
        let y = gpuShownY state sid
        gpuSurfSet state sid 2 nx
        gpuSurfSet state sid 3 ny
        gpuFollowDrag state sid nx ny
        state.Prism.Kick <- true
        // Otherwise the next motion step glides there and repaints.
        if gpuShownX state sid <> x || gpuShownY state sid <> y then
            gpuProject state sid
            gpuMovePanel state sid
            gpuCursorRefresh state ()
            gpuSurfComposeFrame state (gpuDecorated state sid) x y w h
            gpuSurfComposeSlot state sid
        gpuViewport state sid

// Every managed placement ends here, and only this decides what its client sees:
// the size of its grant, which a fixed projection keeps, and whether it is
// maximized, in either mode. Returns whether a CONFIGURE was queued.
// A new grant drops parked frames before changing the requested size. The shown
// buffer keeps its own size and stride until a valid replacement arrives;
// blitting clips to both sizes.
let private gpuWindowGeometry (state: GpuSurfaceState) sid full x y w h =
    let oldFull = gpuSurfGet state sid gpuSurfFull
    let ow = gpuSurfGet state sid 4
    let oh = gpuSurfGet state sid 5
    if w = ow && h = oh && full = oldFull then
        gpuApplyMove state sid x y
        false
    else
        // Neither the box nor the buttons which a contact holds outlive the mode.
        if full <> oldFull then gpuTouchCancelChrome state sid
        let fixedGrant = gpuFixedProjection state sid
        let regrant = not fixedGrant && (w <> ow || h <> oh)
        let informs = regrant || (full <> 0) <> (oldFull <> 0)
        let decorated = gpuDecorated state sid
        let sx = gpuShownX state sid
        let sy = gpuShownY state sid
        if regrant then
            state.Relative <- RelativePointer.revokeSlot sid state.Relative
            gpuDismissPanel state sid
            gpuSurfCancelPending state sid
            gpuSurfSet state sid gpuSurfAwaitFrame 1
        if informs && not fixedGrant then
            // Clients discard a CONFIGURE whose serial is not newer.
            state.NextSerial <- state.NextSerial + 1
            gpuSurfSet state sid gpuSurfSerial state.NextSerial
            // A capture which outlives a change of mode alone follows the serial.
            if RelativePointer.active state.Relative && state.Relative.Slot = sid then
                state.Relative <- { state.Relative with Serial = state.NextSerial }
        gpuSurfSet state sid 2 x
        gpuSurfSet state sid 3 y
        gpuSurfSet state sid 4 w
        gpuSurfSet state sid 5 h
        gpuSurfSet state sid gpuSurfFull full
        gpuFollowDrag state sid x y
        // Fullscreen and a live resize show the whole target at once.
        if full = 1 || gpuResizing state sid then gpuPrismUnretain state.Prism sid
        if state.Prism.On then
            state.Prism.Kick <- true
            if full <> oldFull then state.Prism.Reflow <- true
            if full = 1 then
                // Fullscreen owns the output at once, with no motion.
                state.Prism.Live <- state.Prism.Live &&& ~~~(1 <<< sid)
                PrismMotion.reset state.Prism.Motions.[sid]
        gpuProject state sid
        gpuMovePanel state sid
        gpuCursorRefresh state ()
        // The old logical box also covers a matte painted before the slot was retained.
        gpuSurfComposeFrame state decorated sx sy ow oh
        gpuSurfComposeSlot state sid
        if not (gpuResizing state sid) then gpuViewport state sid
        if informs then gpuQueueConfigure state sid
        informs

let private gpuWindowAction (state: GpuSurfaceState) sid action a b =
    let flags = gpuSurfGet state sid gpuSurfFlags
    let area = gpuWindowLimits state flags
    let marked = (gpuMarking state sid).IsSome
    let facts = gpuWindowFacts state flags marked
    let old = gpuSurfGet state sid gpuSurfFull
    gpuPlanLogical state sid
    let struct (status, x, y, w, h) =
        Server.planWindow state.Desktop action sid old facts state.Width state.Height area a b
    gpuPlanDone state sid
    let mode = status &&& 3
    let moveOnly = status &&& CompositWire.MoveOnly <> 0
    if status < 0 || not (gpuWindowFits state area marked mode x y w h) then 0
    elif moveOnly && (old <> mode || w <> gpuSurfGet state sid 4 || h <> gpuSurfGet state sid 5) then 0
    elif not moveOnly &&
         (action = CompositWire.Move || action = CompositWire.Sibling ||
          (action = CompositWire.Resize && (w <> a || h <> b || mode <> 0))) then 0
    else
        if status &&& CompositWire.EndDrag <> 0 && state.DragSid = sid then state.DragSid <- -1
        // A direct change does not wait for an earlier glide. A move leaves its
        // held CONFIGURE and deadline alone.
        if gpuWindowGeometry state sid mode x y w h then gpuFlushConfigure state sid
        1

let private gpuWindowMoveLocked state sid x y = gpuWindowAction state sid CompositWire.Move x y |> ignore
let private gpuWindowFullscreen state sid = gpuWindowAction state sid CompositWire.Toggle 0 0 |> ignore
let private gpuWindowResizeLocked state sid w h = gpuWindowAction state sid CompositWire.Resize w h

// ---- Prism tiling and motion ----

// Regular decorated toplevels. Popups, the console, legacy surfaces and
// fullscreen windows stay exactly at their logical geometry.
let private gpuPrismMoves (state: GpuSurfaceState) sid =
    gpuSurfGet state sid 0 = 1 && gpuSurfGet state sid gpuSurfWindow = 1 && gpuSurfGet state sid gpuSurfFull <> 1 &&
    (gpuSurfGet state sid gpuSurfFlags &&& (COMP_F_DECORATED ||| COMP_F_NO_FOCUS)) = COMP_F_DECORATED

// The layout places viewports. A negotiating client is asked to fill its own;
// a fixed projection, such as a nested desktop, keeps its grant and is clipped.
let private gpuPrismTileable (state: GpuSurfaceState) sid =
    state.Prism.On && state.ApplicationDesktop && gpuPrismMoves state sid && gpuSurfGet state sid gpuSurfFull = 0

// The layout owns this geometry; the client may not move or resize it.
let private gpuPrismManaged (state: GpuSurfaceState) sid =
    gpuPrismTileable state sid &&
    (PrismLayout.isTiled state.Prism.Windows.[sid] || PrismLayout.isSnapped state.Prism.Windows.[sid])

let private gpuPrismOuter (state: GpuSurfaceState) sid : PrismLayout.Bounds =
    let struct (left, title, border) = frameInsets ()
    PrismLayout.bounds (gpuSurfGet state sid 2 - left) (gpuSurfGet state sid 3 - title)
        (gpuSurfGet state sid 4 + left + border) (gpuSurfGet state sid 5 + title + border)

let private gpuPrismMinimum () =
    let struct (left, title, border) = frameInsets ()
    struct (200 + left + border, 120 + title + border)

// Whether a resize to this origin glides there from a frame already on screen.
// A launch, a drag, reduced motion and a resize in place do not, and a fixed
// projection has no new grant to send.
let private gpuPrismGlides (state: GpuSurfaceState) sid x y =
    let p = state.Prism
    let m = p.Motions.[sid]
    p.On && not p.Reduced && not (gpuDragged state sid) && gpuLive state sid && p.LaunchHeld &&& (1 <<< sid) = 0 &&
    m.Live && m.Identity = p.Identity.[sid] && gpuSurfGet state sid 1 <> 0 &&
    not (gpuFixedProjection state sid) && gpuVisible state sid &&
    (x <> gpuShownX state sid || y <> gpuShownY state sid)

// A client redraws and uploads at its new size as soon as it is configured, which
// would stall the first and fastest part of a glide. Hold only that event for a
// while. A retarget keeps the first deadline, so it cannot postpone it further.
// The shown frame stays retained past the hold, until one of the new size is shown.
let private gpuPrismHoldConfigure (state: GpuSurfaceState) sid x y =
    let p = state.Prism
    let bit = 1 <<< sid
    if not (gpuPrismGlides state sid x y) then p.ConfigHeld <- p.ConfigHeld &&& ~~~bit
    else
        if not (gpuRetained state sid) then
            p.Retained <- p.Retained ||| bit
            // An earlier resize may already have outgrown the frame, and the caller
            // can paint before it projects the new geometry.
            gpuProject state sid
        if p.ConfigHeld &&& bit = 0 then
            p.ConfigHeld <- p.ConfigHeld ||| bit
            p.ConfigDue.[sid] <- deadlineInMs 150L<ms>

// Same bounds check as a planned action, before any serial or grant changes.
let private gpuPrismPlace (state: GpuSurfaceState) sid x y w h =
    let area = gpuWindowLimits state (gpuSurfGet state sid gpuSurfFlags)
    if w >= CompositWire.MinContent && h >= CompositWire.MinContent &&
       gpuWindowFits state area (gpuMarking state sid).IsSome 0 x y w h then
        if w <> gpuSurfGet state sid 4 || h <> gpuSurfGet state sid 5 then gpuPrismHoldConfigure state sid x y
        gpuWindowGeometry state sid 0 x y w h |> ignore

// Lay out the given slots of one workspace. The target of the held slot is
// returned instead of applied.
let private gpuPrismArrange (state: GpuSurfaceState) ws tiling slots held : PrismLayout.Bounds option =
    let p = state.Prism
    let struct (lx, ly, mw, mh) = gpuWindowLimits state COMP_F_DECORATED
    let mutable heldTarget = None
    if ws >= 0 && ws < p.Workspaces.Length && mw >= CompositWire.MinContent && mh >= CompositWire.MinContent then
        let layout = p.Workspaces.[ws]
        let struct (left, title, border) = frameInsets ()
        PrismLayout.beginLayout layout tiling
            (PrismLayout.bounds (lx - left) (ly - title) (mw + left + border) (mh + title + border)) p.Gap
        let struct (minW, minH) = gpuPrismMinimum ()
        for sid = 0 to gpuSurfMax - 1 do
            if slots &&& (1 <<< sid) <> 0 then
                if gpuFixedProjection state sid then
                    PrismLayout.includeProjection layout p.Windows.[sid] (gpuPrismOuter state sid) minW minH
                else PrismLayout.includeWindow layout p.Windows.[sid] (gpuPrismOuter state sid) minW minH
        PrismLayout.arrange layout
        for sid = 0 to gpuSurfMax - 1 do
            if slots &&& (1 <<< sid) <> 0 then
                match PrismLayout.target p.Windows.[sid] with
                | Some b when sid = held -> heldTarget <- Some b
                // It stays under its contact, whose end lays it out again.
                | Some _ when TouchSeat.resting state.Touch sid && gpuPrismManaged state sid -> ()
                | Some b ->
                    // Floating bounds are offered only once, so they cannot wait.
                    if TouchSeat.resting state.Touch sid then gpuTouchCancelChrome state sid
                    gpuPrismPlace state sid (b.X + left) (b.Y + title)
                        (min CompositWire.MaxContentWidth (b.W - left - border))
                        (min CompositWire.MaxContentHeight (b.H - title - border))
                | None -> ()
    heldTarget

// Lay out the current workspace. A drag which has just taken a window out of
// its tile holds that slot.
let private gpuPrismReflow (state: GpuSurfaceState) held : PrismLayout.Bounds option =
    let p = state.Prism
    p.Reflow <- false
    p.Kick <- true
    let mutable slots = 0
    for sid = 0 to gpuSurfMax - 1 do
        if gpuPrismTileable state sid && gpuVisible state sid then slots <- slots ||| (1 <<< sid)
    gpuPrismArrange state (WM.workspace state.Desktop) p.Tiling slots held

// Return tiled windows to their floating bounds on every workspace, minimized
// ones included. Snaps stay unless nothing could undo them afterwards.
let private gpuPrismRestore (state: GpuSurfaceState) unsnap =
    let p = state.Prism
    for ws = 0 to p.Workspaces.Length - 1 do
        let mutable slots = 0
        for sid = 0 to gpuSurfMax - 1 do
            if gpuPrismTileable state sid && WM.workspaceOf state.Desktop sid = ws then
                slots <- slots ||| (1 <<< sid)
                if unsnap then PrismLayout.restore p.Windows.[sid]
        if slots <> 0 then gpuPrismArrange state ws false slots -1 |> ignore

let private gpuPrismRound (value: float) =
    if value >= 0.0 then int (value + 0.5) else -(int (0.5 - value))

// Whether a motion step could be presented now. A hosted output has to wait
// for its parent's reply, which wakes the loop by itself.
let private gpuPrismReady (state: GpuSurfaceState) (now: int64<us>) =
    state.Parent.IsNone || FrameClient.poll state.Desktop (int64 now) true = 0L

// One motion step for the whole output, at the time sampled by the caller.
// Move every slot first, so that each damaged box is painted once with all
// windows at their new positions.
let private gpuPrismAdvance (state: GpuSurfaceState) (sample: int64<us>) ready =
    let p = state.Prism
    p.Kick <- false
    let now = int64 (usToMsFloor sample)
    let focused = WM.focused state.Desktop
    // Classic frames have no intermediate focus state to paint.
    let glow = Theme.isShowcase state.Look.Decoration
    let mutable moving = 0
    let mutable changed = 0
    for sid = 0 to gpuSurfMax - 1 do
        let bit = 1 <<< sid
        if gpuPrismMoves state sid && gpuVisible state sid then
            let m = p.Motions.[sid]
            let dragging = gpuDragged state sid
            let ox = gpuShownX state sid
            let oy = gpuShownY state sid
            let oldFocus = gpuShownFocus state sid
            // A touched title or edge stops where it is seen. The glide goes on if the
            // contact ends without a movement.
            let resting = TouchSeat.resting state.Touch sid
            let goalX = if resting then ox else gpuSurfGet state sid 2
            let goalY = if resting then oy else gpuSurfGet state sid 3
            let hold =
                state.Parent.IsSome && not p.Reduced && not dragging && not m.Entering &&
                (p.LaunchHeld &&& bit <> 0 || not m.Live || m.Identity <> p.Identity.[sid])
            if hold then
                // Launch afresh at the current geometry, with no time elapsed.
                p.LaunchHeld <- p.LaunchHeld ||| bit
                PrismMotion.reset m
            else gpuPrismUnhold p sid
            // A held launch needs no frames of its own; the reply starts it.
            if PrismMotion.update m now p.Identity.[sid] goalX goalY
                   (gpuSurfGet state sid 4) (gpuSurfGet state sid 5) (glow && sid = focused) dragging false p.Reduced &&
               not hold then
                moving <- moving ||| bit
            // Content is never scaled. Skip the inset of m.X, which is only
            // meaningful together with the animated width.
            let x = gpuPrismRound (m.XAxis.Value + m.Slide.Value)
            let y = m.Y
            p.ShownX.[sid] <- x
            p.ShownY.[sid] <- y
            p.Live <- p.Live ||| bit
            let moved = x <> ox || y <> oy
            // The glow repaints the frame and its shadow even in place.
            if moved || (glow && m.Focus <> oldFocus) then
                p.FromX.[sid] <- ox
                p.FromY.[sid] <- oy
                changed <- changed ||| bit
                if moved then gpuProject state sid
        else
            gpuPrismUnhold p sid
            // A restored window launches again. One which only left with its
            // workspace keeps its motion, for a quick switch back.
            if state.Hidden &&& bit <> 0 then PrismMotion.reset p.Motions.[sid]
            if p.Live &&& bit <> 0 then
                p.Live <- p.Live &&& ~~~bit
                if gpuSurfGet state sid 0 = 1 then gpuProject state sid
    p.Moving <- moving
    // Keep an earlier deadline while blocked, so that the reply steps at once.
    let next = deadlineAtUs (sample + 16000L<us>)
    p.NextFrame <-
        if moving = 0 then deadlineNever
        elif ready then next
        else deadlineEarliest p.NextFrame next
    if changed <> 0 then
        for sid = 0 to gpuSurfMax - 1 do
            if changed &&& (1 <<< sid) <> 0 then
                let decorated = gpuDecorated state sid
                // Reserve this frame's shadow before clipping its damage.
                if decorated then gpuChrome state sid |> ignore
                let x = p.ShownX.[sid]
                let y = p.ShownY.[sid]
                let ox = p.FromX.[sid]
                let oy = p.FromY.[sid]
                let struct (w, h) = gpuShownSize state sid
                let dx = abs (x - ox)
                let dy = abs (y - oy)
                if dx < w && dy < h then
                    gpuSurfComposeFrame state decorated (min x ox) (min y oy) (w + dx) (h + dy)
                else
                    gpuSurfComposeFrame state decorated ox oy w h
                    gpuSurfComposeFrame state decorated x y w h
                gpuMovePanel state sid
        gpuCursorRefresh state ()

// Back to logical geometry, for an output which opted out. The caller repaints.
let private gpuPrismStop (state: GpuSurfaceState) =
    let p = state.Prism
    let live = p.Live ||| p.Retained
    p.Live <- 0
    p.Retained <- 0
    p.Moving <- 0
    p.LaunchHeld <- 0
    p.LaunchSent <- 0
    p.NextFrame <- deadlineNever
    p.Kick <- false
    p.Reflow <- false
    p.DragMoved <- false
    p.ClickSid <- -1
    for sid = 0 to gpuSurfMax - 1 do
        PrismMotion.reset p.Motions.[sid]
        if live &&& (1 <<< sid) <> 0 && gpuSurfGet state sid 0 = 1 then gpuProject state sid
        gpuFlushConfigure state sid

// Send each held CONFIGURE at its deadline, or once its window no longer moves,
// which includes a hidden one. The deadline also holds while no step can be shown,
// and during a title drag, which rests at every step.
let private gpuPrismConfigure (state: GpuSurfaceState) =
    let p = state.Prism
    let mutable mask = p.ConfigHeld
    while mask <> 0 do
        let sid = gpuFirstSlot mask
        mask <- mask &&& (mask - 1)
        if (p.Moving &&& (1 <<< sid) = 0 && not (gpuDragged state sid)) || deadlinePassed p.ConfigDue.[sid] then
            gpuFlushConfigure state sid

// Runs before the loop samples damage, so the final step is presented too.
let private gpuPrismWork (state: GpuSurfaceState) =
    let p = state.Prism
    if p.On then
        if p.SeenHidden <> state.Hidden then
            p.SeenHidden <- state.Hidden
            p.Reflow <- true
        if p.Reflow then gpuPrismReflow state -1 |> ignore
        if p.Kick || (p.Moving <> 0 && deadlinePassed p.NextFrame) then
            let now = nowUs ()
            let ready = gpuPrismReady state now
            // Input steps even while the parent is busy; the timer waits.
            if p.Kick || ready then gpuPrismAdvance state now ready
        // After the step, so that Moving reflects any new target.
        gpuPrismConfigure state

// Windows revealed by a workspace change slide in from its side. A window
// which came along with the user is already on screen.
let private gpuPrismSlide (state: GpuSurfaceState) previous keep =
    let p = state.Prism
    if p.On then
        let offset = if WM.workspace state.Desktop > previous then 96 else -96
        let now = int64 (nowMs ())
        for sid = 0 to gpuSurfMax - 1 do
            if sid <> keep && gpuPrismMoves state sid && gpuVisible state sid then
                PrismMotion.workspace p.Motions.[sid] now offset
        p.Reflow <- true

// The grab origin is logical. Motion snaps to it for the whole drag.
let private gpuBeginDrag (state: GpuSurfaceState) sid edges =
    // Before a resize drag starts withholding sizes of its own. A title drag only
    // moves, so an earlier size keeps its deadline.
    if edges <> 0u then gpuFlushConfigure state sid
    state.DragSid <- sid
    state.DragEdges <- edges
    state.Prism.Kick <- true
    gpuPlanLogical state sid
    Server.beginDrag state.Desktop sid edges
        (edges <> 0u && gpuDesktopNegotiatesSize state (gpuSurfGet state sid gpuSurfFlags))
    gpuPlanDone state sid

// First real movement of a drag: take the window out of its tile or snap. Its frame was
// pressed at one point and is to stay under the other. Returns whether the window may
// have been placed anew, so that the drag has to start over from there.
let private gpuPrismDetach (state: GpuSurfaceState) sid (from: PrismLayout.Bounds) resized pressX pressY heldX heldY =
    let win = state.Prism.Windows.[sid]
    if not (gpuPrismTileable state sid) then false
    // A client which resizes keeps the size of its snap. A projection
    // would stay clipped to it, so give its own size back.
    elif PrismLayout.isTiled win || (PrismLayout.isSnapped win && gpuFixedProjection state sid) then
        PrismLayout.detach win
        match gpuPrismReflow state sid with
        | Some b when not resized ->
            // Back to its floating size, still held at the same
            // relative point of the title bar.
            let struct (left, title, border) = frameInsets ()
            let struct (lx, ly, mw, mh) = gpuWindowLimits state (gpuSurfGet state sid gpuSurfFlags)
            let w = min mw (b.W - left - border)
            let h = min mh (b.H - title - border)
            let struct (x, y) =
                if state.Look.Decoration.TabStyle = Theme.Spine then
                    // Keep the pressed point of the tab under the pointer. Only
                    // a window shorter than the tab can cut it above that point.
                    let tab = (gpuNode state sid).Geometry
                    let gripX = gpuClamp (pressX - from.X) 0 (tab.TitleBarWidth - 1)
                    let gripY = gpuClamp (pressY - from.Y) 0 (min tab.TitleBarHeight (h + title + border) - 1)
                    struct (heldX - gripX, heldY - gripY)
                else
                    let grab = (heldX - from.X) * b.W / max 1 from.W
                    struct (heldX - grab, from.Y)
            gpuPrismPlace state sid (gpuClamp (x + left) lx (lx + mw - w))
                (gpuClamp (y + title) ly (ly + mh - h)) w h
        | _ -> ()
        true
    else
        PrismLayout.unsnap win
        false

let private gpuPrismDragMoved (state: GpuSurfaceState) sid pressX pressY =
    let p = state.Prism
    if p.On && not p.DragMoved then
        p.DragMoved <- true
        p.ClickSid <- -1
        let from = gpuPrismOuter state sid
        if gpuPrismDetach state sid from (state.DragEdges <> 0u) pressX pressY state.PointerX state.PointerY then
            gpuBeginDrag state sid state.DragEdges
        p.DragFrom <- gpuPrismOuter state sid

// A moved window was let go at this point. Near an edge it snaps there, and can
// return to the box which it had before the drag.
let private gpuPrismDrop (state: GpuSurfaceState) sid from x y =
    let p = state.Prism
    let ws = WM.workspace state.Desktop
    if ws >= 0 && ws < p.Workspaces.Length && gpuPrismTileable state sid then
        let struct (minW, minH) = gpuPrismMinimum ()
        match PrismLayout.snapPreview p.Workspaces.[ws] x y minW minH with
        | Some b ->
            PrismLayout.snap p.Windows.[sid] from b
            p.Reflow <- true
        | None -> ()

let private gpuPrismRelease (state: GpuSurfaceState) sid resized =
    let p = state.Prism
    if p.On then
        p.Kick <- true
        if p.DragMoved && not resized then gpuPrismDrop state sid p.DragFrom state.PointerX state.PointerY
        p.DragMoved <- false

// A second press on a title bar undoes a snap, or else toggles maximize.
let private gpuPrismDoubleClick (state: GpuSurfaceState) sid =
    let p = state.Prism
    if not p.On then false
    else
        let now = int64 (nowMs ())
        let again = p.ClickSid = sid && now - p.ClickMs < 400L
        p.ClickSid <- if again then -1 else sid
        p.ClickMs <- now
        if again then
            if gpuPrismTileable state sid && PrismLayout.isSnapped p.Windows.[sid] then
                PrismLayout.restore p.Windows.[sid]
                p.Reflow <- true
            else gpuWindowFullscreen state sid
        again

let private gpuWindowCreate (state: GpuSurfaceState) owner (port: GpuServerPort) parent flags (q: Graphics.OpenWindow) =
    let area = gpuWindowLimits state flags
    let facts =
        gpuWindowFacts state flags port.Marking.IsSome |||
        (if state.Shell.IsSome then CompositWire.ShellPlacement else 0) |||
        (if q.Placement = -1 then CompositWire.Absolute else 0)
    // An opted-in desktop can be smaller than an app's default size. Offer a
    // negotiating client what fits; the plan and grant checks are unchanged.
    // An output-sized guest keeps its frameless start.
    let struct (_, _, areaW, areaH) = area
    let constrain =
        state.Prism.On && gpuDesktopNegotiatesSize state flags &&
        areaW >= CompositWire.MinContent && areaH >= CompositWire.MinContent &&
        q.W <= CompositWire.MaxContentWidth && q.H <= CompositWire.MaxContentHeight &&
        not (q.W = state.Width && q.H = state.Height)
    let wantW = if constrain then min q.W areaW else q.W
    let wantH = if constrain then min q.H areaH else q.H
    gpuPlanLogical state parent
    let struct (mode, x, y, w, h) =
        Server.planOpen state.Desktop parent facts state.Width state.Height area port.X port.Y q.X q.Y wantW wantH
    gpuPlanDone state parent
    if w <> wantW || h <> wantH || not (gpuWindowFits state area port.Marking.IsSome mode x y w h) then -1
    else
        let sid = gpuSurfCreate state owner x y w h
        if sid >= 0 then
            gpuSurfSet state sid gpuSurfWindow 1
            gpuSurfSet state sid gpuSurfFlags flags
            if gpuFixedProjection state sid then
                gpuSurfSet state sid gpuSurfBufW w
                gpuSurfSet state sid gpuSurfBufH h
            gpuSurfSet state sid gpuSurfFull mode
            if w <> q.W || h <> q.H then
                // Frames of the requested size are superseded, not invalid.
                state.NextSerial <- state.NextSerial + 1
                gpuSurfSet state sid gpuSurfSerial state.NextSerial
            gpuProject state sid
            if (flags &&& COMP_F_NO_FOCUS) = 0 then
                // Stage the initial size for the focus-in batch.
                DeliveryClient.control state.Desktop sid false DeliveryWire.Configure (gpuSurfGet state sid gpuSurfSerial) |> ignore
                gpuWindowFocus state sid
            else gpuSurfComposeSlot state sid
            // Tile it and take its first motion step before it is presented.
            gpuPrismWork state
            gpuCursorRefresh state ()
            gpuSurfFlushDirty state
            gpuViewport state sid
            if (flags &&& COMP_F_NO_FOCUS) <> 0 then gpuQueueConfigure state sid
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
    // Only windows are touched, and each of them ends here.
    TouchSeat.drop state.Touch sid
    let rc = gpuSurfDrop state sid
    gpuCursorRefresh state ()
    gpuSurfFlushDirty state
    rc

let private gpuEventKey (state: GpuSurfaceState) sid code value stamp mods =
    DeliveryClient.key (gpuEventTarget state sid) code value stamp mods

let private gpuContentPoint (state: GpuSurfaceState) sid px py : struct (int * int) =
    // A grab may leave the viewport, but never points into hidden content.
    // While a frame is retained, stay inside both its size and the new one.
    let struct (grantW, grantH) = gpuBufferSize state sid
    let struct (w, h) = gpuShownSize state sid
    struct (PrismLayout.viewportPoint (gpuShownX state sid) w grantW px,
            PrismLayout.viewportPoint (gpuShownY state sid) h grantH py)

let private gpuEventPointer (state: GpuSurfaceState) sid stamp priority =
    let struct (x, y) = gpuContentPoint state sid state.PointerX state.PointerY
    DeliveryClient.pointer (gpuEventTarget state sid) x y state.Buttons stamp priority

let private gpuEventButton (state: GpuSurfaceState) sid button value stamp =
    DeliveryClient.button (gpuEventTarget state sid) button value stamp

let private gpuEventAxis (state: GpuSurfaceState) sid wheel hwheel stamp =
    DeliveryClient.axis (gpuEventTarget state sid) wheel hwheel stamp

// A parent window and a physical seat both deliver evdev keys to the
// focused child. Failure must release focus, never strand a modifier.
let private gpuForwardKey state code value stamp mods =
    let sid = WM.focused state.Desktop
    if sid >= 0 && gpuFocusReady state sid && code > 0 && not (gpuEventKey state sid code value stamp mods) then
        gpuWindowFocus state -1

let private gpuChangeSource (state: GpuSurfaceState) id =
    if SourceSeat.select state.InputSeat id then
        let sid = WM.focused state.Desktop
        gpuDismissPanel state sid
        if sid >= 0 && gpuHasAdapter state sid &&
           (match state.Parent with None -> true | Some p -> p.Focused) then
            SourceSeat.grant state.InputSeat (int64 (cycles ()))
            // A focus-in which is still queued will bring this session with it.
            if gpuFocusReady state sid then
                let target = gpuEventTarget state sid
                if not (DeliveryClient.session target (LeaseClient.token state.Desktop sid)) then
                    gpuWindowFocus state -1

let private gpuPointerReady state sid =
    if gpuConfigPending state sid &&
       gpuDesktopNegotiatesSize state (gpuSurfGet state sid gpuSurfFlags) then
        // Do not queue coordinates for the new content size before CONFIGURE.
        // Input ends a glide's hold.
        state.Prism.ConfigHeld <- state.Prism.ConfigHeld &&& ~~~(1 <<< sid)
        gpuEventControl state sid
        not (gpuConfigPending state sid)
    else true

// Hit the whole frame, but only forward pointer coordinates inside the client.
// Keep the last focus on the background and during panel/menu interaction.
let private gpuPointerFocus (state: GpuSurfaceState) sid =
    if state.FocusFollowsMouse && sid >= 0 && state.GrabSid < 0 && state.DragSid < 0 &&
       state.PopupBottom = 0 && (gpuSurfGet state sid gpuSurfFlags &&& COMP_F_NO_FOCUS) = 0 &&
       TouchSeat.mayFocus state.Touch (WM.focused state.Desktop) sid then
        gpuSetWindowFocus state sid false
        true
    else false

let private gpuTouchHeld (state: GpuSurfaceState) = TouchSeat.primary state.Touch >= 0

// While a contact holds the primary button, hovering would drag what it holds.
let private gpuPointerDeliver (state: GpuSurfaceState) stamp moved =
    let sid = if state.GrabSid >= 0 then state.GrabSid else gpuWindowHit state state.PointerX state.PointerY
    if sid >= 0 && not (gpuTouchHeld state) then
        let focused = sid = WM.focused state.Desktop || (moved && gpuPointerFocus state sid)
        if focused && gpuFocusReady state sid &&
           (state.GrabSid >= 0 || gpuWindowContent state sid) && gpuPointerReady state sid then
            gpuEventPointer state sid stamp false

let private gpuComposeOverlay (state: GpuSurfaceState) (ov: HostedOverlay) =
    Slices.forget state.Covered
    let inset = ov.TopInset ()
    gpuSurfComposeBox state 0 0 state.Width inset
    let struct (right, bottom) = ov.PopupBounds ()
    gpuSurfComposeBox state 0 inset (max right state.PopupRight) (max bottom state.PopupBottom)
    state.PopupRight <- right
    state.PopupBottom <- bottom

// ---- Live appearance ----

let private gpuCancelDrag (state: GpuSurfaceState) =
    gpuTouchCancelChromes state
    let sid = state.DragSid
    if sid >= 0 then
        state.DragSid <- -1
        state.Prism.DragMoved <- false
        // A resize withholds its last size from the client until it ends.
        if state.DragEdges <> 0u && gpuConfigPending state sid then gpuEventControl state sid

let private gpuDropFrames (state: GpuSurfaceState) =
    match state.Chrome with
    | Some chrome -> for sid = 0 to gpuSurfMax - 1 do chrome.Nodes.[sid] <- None
    | None -> ()
    Slices.forget state.Covered

// Drop every raster made for the old style, then select the new backdrop
// before anything is painted over it.
let private gpuRestyle (state: GpuSurfaceState) =
    Composit.WindowDecorations.syncFromTheme ()
    state.FocusFollowsMouse <- (state.Look.Decoration.TabStyle = Theme.Wm2)
    gpuDropFrames state
    gpuConfigureSurface state.Look
    gpuWallpaper state |> ignore

// The frame grew or shrank around its client. Keep the client's size and
// position in the floating bounds, which are those of the frame.
let private gpuPrismReframe (state: GpuSurfaceState) (struct (left0, top0, border0)) (struct (left, top, border)) =
    for win in state.Prism.Windows do
        if win.HasFloat then
            let b = win.Float
            win.Float <-
                PrismLayout.bounds (b.X + left0 - left) (b.Y + top0 - top)
                    (b.W + left + border - left0 - border0) (b.H + top + border - top0 - border0)

// Theme.onChanged only sets a flag, because it can fire inside a panel or
// managed shell call. This runs between events, never inside a paint. It does
// not change the shared appearance itself, so it cannot feed back.
let private gpuAdoptLook (state: GpuSurfaceState) =
    let p = state.Prism
    let previous = state.Look
    let next = Theme.currentAppearance ()
    let wasOn = p.On
    let on = gpuOptedIn next || (p.KeepOn && wasOn)
    let styled = not (gpuSameStyle previous next)
    let repaint = styled || on <> wasOn || state.LookDamage
    let gap = gpuClamp next.Gap 0 48
    let retiled = p.Tiling <> next.Tiling
    // Spine's own gap follows the layout gap, so its frames can change shape
    // without a change of style.
    let regapped =
        not styled && next.Decoration.TabStyle = Theme.Spine &&
        Theme.decorationGapFor previous <> Theme.decorationGapFor next
    state.Look <- next
    state.LookChanged <- false
    state.LookDamage <- false
    p.KeepOn <- false
    if repaint || regapped || retiled || p.Gap <> gap || p.Reduced = next.Motion then
        // A requested frame absorbs all damage below into one full repaint.
        if repaint || regapped then Server.request state.Desktop
        if styled then gpuRestyle state
        elif regapped then gpuDropFrames state
        // The managed shell must know its style before it reports its height.
        match state.Layer with
        | Some layer ->
            Shell.setAppearance layer next
            if repaint then layer.Invalid <- true
        | None -> ()
        // themeInsets reads the current gap, but the old Spine frames had the old one.
        let struct (oldLeft, top0, border0) = themeInsets previous.Decoration
        let left0 =
            if previous.Decoration.TabStyle = Theme.Spine then
                oldLeft - Theme.decorationGap () + Theme.decorationGapFor previous
            else oldLeft
        let before = struct (left0, top0, border0)
        let after = frameInsets ()
        let struct (left, top, border) = after
        let inset = gpuTopInset state
        let framed = left <> left0 || top <> top0 || border <> border0
        // Opting in or out alone also changes the work area of a wm2 frame.
        let resized = on <> wasOn && next.Decoration.BorderWidth <> border
        let moved = framed || resized || inset <> state.TopInset
        state.TopInset <- inset
        if moved || retiled || on <> wasOn then gpuCancelDrag state
        if framed then gpuPrismReframe state before after
        p.Gap <- gap
        p.Tiling <- next.Tiling
        p.Reduced <- not next.Motion
        if wasOn && (not on || (retiled && not next.Tiling)) then gpuPrismRestore state (not on)
        p.On <- on
        if moved then
            // The layout below places its own windows.
            for sid = 0 to gpuSurfMax - 1 do
                if gpuSurfOk state sid = 1 && gpuSurfGet state sid gpuSurfWindow = 1 && not (gpuPrismManaged state sid) then
                    gpuWindowAction state sid CompositWire.Reflow 0 0 |> ignore
            Option.iter (gpuPlacePanel state) state.Candidate
        if on then
            if not wasOn then
                // Take the windows over where they are, without a launch.
                let now = nowUs ()
                for motion in p.Motions do
                    PrismMotion.reset motion
                    PrismMotion.workspace motion (int64 (usToMsFloor now)) 0
                gpuPrismAdvance state now (gpuPrismReady state now)
            p.Reflow <- true
            p.Kick <- true
        elif wasOn then gpuPrismStop state
        Option.iter (fun (layer: Shell.Layer) -> Shell.setReducedMotion layer p.Reduced) state.Layer
        gpuPrismWork state
        match state.Overlay with
        | Some ov ->
            ov.SetReducedMotion p.Reduced
            gpuComposeOverlay state ov
        | None -> ()
        match state.Shell with
        | Some shell -> Option.iter (fun restyled -> restyled (Theme.appearanceSpec next)) shell.Restyled
        | None -> ()
        gpuCursorRefresh state ()

// Shortcuts change the shared appearance, so the settings panel agrees.
let private gpuTune (state: GpuSurfaceState) (next: Theme.Appearance) =
    state.Prism.KeepOn <- true
    Theme.setAppearance next

let private gpuNoteInput (state: GpuSurfaceState) stamp =
    if stamp > 0L then
        let elapsed = int64 (cycles ()) - stamp
        if elapsed > state.MaxInputUs * int64 tscPerUs then
            state.MaxInputUs <- elapsed / int64 (max 1 tscPerUs)

let private gpuPointerApply (state: GpuSurfaceState) (source: GpuInputSource) stamp =
    // Captured motion never enters the seat, so there is no position to apply.
    if not (RelativePointer.active state.Relative) && (source.Pending || not state.PointerOn) then
        gpuNoteInput state stamp
        let ox = state.PointerX
        let oy = state.PointerY
        let first = not state.PointerOn
        let redrawOld = state.PointerOn && not state.PointerHidden
        let struct (x, y) = SeatClient.apply state.Desktop source.Index
        state.PointerX <- x
        state.PointerY <- y
        source.Pending <- false
        state.PointerOn <- true
        let s = state.DragSid
        if s >= 0 then
            let flags = gpuSurfGet state s gpuSurfFlags
            let struct (lx, ly, mw, mh) = gpuWindowLimits state flags
            if ox <> x || oy <> y then gpuPrismDragMoved state s ox oy
            let struct (x, y, w, h) = Server.drag state.Desktop lx ly mw mh
            if state.DragEdges = 0u then gpuWindowMoveLocked state s x y
            elif w > 0 && h > 0 && w <= mw && h <= mh && x >= lx && y >= ly &&
                 x <= lx + mw - w && y <= ly + mh - h then gpuWindowGeometry state s 0 x y w h |> ignore
        gpuCursorRefresh state ()
        if redrawOld then gpuSurfComposeBox state ox oy (ox + state.Cursor.W) (oy + state.Cursor.H)
        if not state.PointerHidden then
            gpuSurfComposeBox state state.PointerX state.PointerY (state.PointerX + state.Cursor.W) (state.PointerY + state.Cursor.H)
        // Under the chooser the cursor moves, but nothing is hovered or focused.
        let modal = PasteDesktop.active state.Paste
        let hovers = s < 0 && state.GrabSid < 0 && not modal && not (gpuTouchHeld state)
        match state.Layer with
        | Some layer when hovers -> Shell.panelMove layer state.PointerX state.PointerY
        | None when hovers ->
            match state.Overlay with
            | Some ov ->
                if ov.Move state.PointerX state.PointerY then
                    gpuComposeOverlay state ov
            | None -> ()
        | _ -> ()
        if s < 0 && not modal then gpuPointerDeliver state stamp (first || ox <> state.PointerX || oy <> state.PointerY)

let private gpuSwitch state ws move =
    let current = WM.focused state.Desktop
    let previous = WM.workspace state.Desktop
    if move && current >= 0 then WM.moveToWorkspace state.Desktop current ws
    if WM.selectWorkspace state.Desktop ws then
        gpuPrismSlide state previous (if move then current else -1)

        let next = if move && current >= 0 then current else WM.top state.Desktop (gpuEligible state)
        gpuWindowFocus state next
        gpuTouchCancelHidden state
        state.WindowsChanged <- true
        Server.request state.Desktop

// Bring a window back from minimization or from another workspace.
let private gpuShowWindow (state: GpuSurfaceState) sid =
    state.Hidden <- state.Hidden &&& ~~~(1 <<< sid)
    let previous = WM.workspace state.Desktop
    if WM.selectWorkspace state.Desktop (WM.workspaceOf state.Desktop sid) then
        gpuPrismSlide state previous -1
        state.WindowsChanged <- true
        Server.request state.Desktop
    gpuWindowFocus state sid
    gpuTouchCancelHidden state

let private gpuOverlayAction (state: GpuSurfaceState) (act: HostedOverlayAction) =
    match act with
    | OverlayNone -> ()
    | OverlaySelectSource id -> gpuChangeSource state id
    | OverlayFocusWindow sid ->
        if gpuSurfOk state sid = 1 && gpuSurfGet state sid gpuSurfWindow = 1 then
            gpuShowWindow state sid
    | OverlaySwitchWorkspace workspace -> gpuSwitch state workspace false
    | OverlayFocusOrOpen (title, onExisting, onOpen) ->
        let mutable existing = -1
        if title <> "" then
            for sid = 0 to gpuSurfMax - 1 do
                if gpuSurfOk state sid = 1 && gpuSurfGet state sid gpuSurfWindow = 1 && gpuTitle state sid = title then
                    existing <- sid
        if existing >= 0 then
            gpuShowWindow state existing
            onExisting ()
        else
            match onOpen () with
            | Some port -> state.PendingAttach <- Some port
            | None -> ()

let private gpuWindowMinimize (state: GpuSurfaceState) sid =
    state.Hidden <- state.Hidden ||| (1 <<< sid)
    // A contact can minimize a window which does not have the focus.
    if sid = WM.focused state.Desktop then gpuWindowFocus state (WM.top state.Desktop (gpuEligible state))
    else gpuSurfComposeSlot state sid
    gpuTouchCancelHidden state

// The part of the frame at this point which acts now, as a contact would hold it.
let private gpuChromePart (state: GpuSurfaceState) sid px py =
    if not (gpuDecorated state sid) then TouchSeat.NoPart
    else
        match Window.hit (gpuNode state sid) px py with
        | Scene.Close -> TouchSeat.CloseButton
        | Scene.Maximize -> TouchSeat.MaximizeButton
        | Scene.Minimize when state.Layer.IsSome || state.Overlay.IsSome -> TouchSeat.MinimizeButton
        | Scene.Resize edges when gpuWindowResizable state sid -> TouchSeat.Border + int edges
        | Scene.Move when gpuSurfGet state sid gpuSurfFull = 0 -> TouchSeat.Title
        | _ -> TouchSeat.NoPart

// Spine's tab has no maximize or minimize buttons: the right and middle pointer
// buttons do that. True if the press was one of them on such a tab.
let private gpuSpineTabButton (state: GpuSurfaceState) sid button =
    if (button = 1 || button = 2) && sid >= 0 && state.GrabSid < 0 && TouchSeat.chrome state.Touch sid < 0 &&
       state.Look.Decoration.TabStyle = Theme.Spine && gpuDecorated state sid &&
       (gpuSurfGet state sid gpuSurfFlags &&& COMP_F_NO_FOCUS) = 0 then
        match Window.hit (gpuNode state sid) state.PointerX state.PointerY with
        | Composit.ScenePolicy.Move ->
            gpuWindowFocus state sid
            state.Prism.ClickSid <- -1
            if button = 1 then gpuWindowFullscreen state sid
            elif state.Layer.IsSome || state.Overlay.IsSome then gpuWindowMinimize state sid
            true
        | _ -> false
    else false

// The primary button on the panel, from the pointer or a contact.
let private gpuPanelButton (state: GpuSurfaceState) x y pressed =
    match state.Layer with
    | Some layer ->
        Shell.panelButton layer x y pressed |> ignore
        gpuCursorRefresh state ()
    | None ->
        match state.Overlay with
        | Some ov ->
            let act = ov.Button x y pressed
            gpuOverlayAction state act
            if pressed then gpuComposeOverlay state ov
            gpuCursorRefresh state ()
        | None -> ()

let private gpuWindowButton (state: GpuSurfaceState) lane button down stamp =
    gpuNoteInput state stamp
    // A real press takes over from a contact which holds the primary button.
    if down = 1 && gpuTouchHeld state then
        gpuTouchFinish state (TouchSeat.primary state.Touch) TouchSeat.Cancel stamp
    let onPanel = state.GrabSid < 0 && state.DragSid < 0 && shellCaptures state state.PointerY
    if button = 0 then
        if down = 1 && onPanel then state.PanelLane <- lane
        elif state.PanelLane = lane then state.PanelLane <- -1
    if onPanel then
        if button = 0 then gpuPanelButton state state.PointerX state.PointerY (down = 1)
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
            gpuPrismRelease state s resized
            // A fixed projection has a final viewport to log, but no CONFIGURE.
            if resized && (gpuConfigPending state s || gpuFixedProjection state s) then gpuViewport state s
            if resized && gpuConfigPending state s then gpuEventControl state s
            gpuPointerFocus state sid |> ignore
        elif state.DragSid < 0 then
            let mutable decoration = down = 1 && gpuSpineTabButton state sid button
            if down = 1 && button = 0 && state.GrabSid < 0 then
                if sid < 0 then gpuWindowFocus state -1
                elif (gpuSurfGet state sid gpuSurfFlags &&& COMP_F_NO_FOCUS) = 0 then
                    gpuWindowFocus state sid
                    // wm2's resize child overlaps the client. Hit-test chrome
                    // before forwarding an otherwise ordinary content press.
                    // A frame which a contact holds is not the pointer's to use.
                    if TouchSeat.chrome state.Touch sid >= 0 then
                        decoration <- gpuChromePart state sid state.PointerX state.PointerY <> TouchSeat.NoPart
                    elif gpuDecorated state sid then
                        decoration <- true
                        let px = state.PointerX
                        let py = state.PointerY
                        let hit = Window.hit (gpuNode state sid) px py
                        let toggled = (match hit with Scene.Move -> gpuPrismDoubleClick state sid | _ -> false)
                        match hit with
                        | _ when toggled -> ()
                        | Scene.Minimize when state.Layer.IsSome || state.Overlay.IsSome ->
                            gpuWindowMinimize state sid
                        | Scene.Resize edges when gpuWindowResizable state sid ->
                            state.Prism.DragMoved <- false
                            gpuBeginDrag state sid edges
                        | Composit.ScenePolicy.Close ->
                            gpuQueueClose state sid
                        | Composit.ScenePolicy.Maximize -> gpuWindowFullscreen state sid
                        | Composit.ScenePolicy.Move when gpuSurfGet state sid gpuSurfFull = 0 ->
                            state.Prism.DragMoved <- false
                            gpuBeginDrag state sid 0u
                        | _ -> decoration <- false
            if not decoration && sid >= 0 && sid = (WM.focused state.Desktop) && state.DragSid < 0 &&
               gpuFocusReady state sid &&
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

// A button of the pointer, which the chooser sees first. It takes other buttons only
// while it is open, but never the release of a press which a window has seen.
let private gpuPointerButton (state: GpuSurfaceState) lane button down stamp =
    let chooser = state.Paste
    let held = button >= 0 && button < 5 && (state.Buttons &&& (1 <<< button)) <> 0
    let consumed =
        if button = 0 then PasteDesktop.pointer chooser state.PointerX state.PointerY (down = 1)
        else PasteDesktop.active chooser && (down = 1 || not held)
    if consumed then
        gpuNoteInput state stamp
        gpuPasteRefresh state
    else gpuWindowButton state lane button down stamp

let private gpuScroll (state: GpuSurfaceState) wheel horizontal stamp =
    match state.Layer with
    | _ when PasteDesktop.active state.Paste -> ()
    | Some layer when state.GrabSid < 0 && shellCaptures state state.PointerY ->
        Shell.panelScroll layer state.PointerX state.PointerY (-wheel) |> ignore
    | _ ->
        let sid = if state.GrabSid >= 0 then state.GrabSid else gpuWindowHit state state.PointerX state.PointerY
        if sid >= 0 && sid = WM.focused state.Desktop && (state.GrabSid >= 0 || gpuWindowContent state sid) &&
           gpuFocusReady state sid && gpuPointerReady state sid then
            gpuEventAxis state sid wheel horizontal stamp

// The focused owner gets buttons wherever the hidden pointer was left. Do not
// send that position: a client could mistake it for motion.
let private gpuRelativeButton (state: GpuSurfaceState) button down stamp =
    gpuNoteInput state stamp
    let sid = state.Relative.Slot
    if button = 0 then
        state.PanelLane <- -1
        // Capture excludes the chooser, which only has to know who got this press.
        PasteDesktop.pointer state.Paste state.PointerX state.PointerY (down = 1) |> ignore
    if button >= 0 && button < 5 then
        let mask = 1 <<< button
        if down = 1 || (state.Buttons &&& mask) <> 0 then
            if gpuFocusReady state sid && gpuPointerReady state sid then
                state.Buttons <- if down = 1 then state.Buttons ||| mask else state.Buttons &&& (~~~mask)
                // A button still held when capture ends stays with this window.
                state.GrabSid <- if state.Buttons <> 0 then sid else -1
                if not (gpuEventButton state sid button down stamp) then gpuWindowFocus state -1
            elif down = 0 then gpuWindowFocus state -1
    gpuCursorRefresh state ()

// True if capture consumed the event. Keys always take the ordinary path,
// which handles system shortcuts before the focused window sees anything.
let private gpuRelativeInput (state: GpuSurfaceState) (source: GpuInputSource) kind code value stamp =
    // Track presses even without capture: one may be released during it.
    let button = if kind = INPUT_BTN && code >= 0 && code < 5 then 1 <<< code else 0
    let held = source.Held &&& button <> 0
    if value = 0 then source.Held <- source.Held &&& ~~~button
    if not (gpuRelativeCaptured state) then
        if value <> 0 then source.Held <- source.Held ||| button
        false
    // A lane without a relative device neither feeds nor disturbs capture. It
    // may only finish a press which the desktop already saw from it.
    elif (kind = INPUT_REL || kind = INPUT_BTN) &&
         not (RelativePointer.announced source.Index state.Relative) && not (held && value = 0) then true
    elif kind = INPUT_REL && (code = 0 || code = 1) then
        gpuNoteInput state stamp
        state.Relative <- RelativePointer.motion source.Index code value stamp state.Relative
        true
    // An absolute device has no raw deltas to offer.
    elif kind = INPUT_ABS then true
    elif kind = INPUT_BTN then
        if value <> 0 then source.Held <- source.Held ||| button
        gpuRelativeButton state code (if value = 0 then 0 else 1) stamp
        true
    elif kind = INPUT_REL && (code = 6 || code = 8) then
        let sid = state.Relative.Slot
        if gpuFocusReady state sid && gpuPointerReady state sid then
            gpuEventAxis state sid (if code = 8 then -value else 0) (if code = 6 then value else 0) stamp
        true
    else false

// ---- Touch: contacts of this desktop ----

// The pointer is pressing, dragging or captured, or another contact is primary.
// A new contact must then leave the focus and the panel alone. It may still take
// the frame of a window which none of them holds.
let private gpuTouchBusy (state: GpuSurfaceState) =
    state.GrabSid >= 0 || state.DragSid >= 0 || state.Buttons <> 0 || state.PanelLane >= 0 ||
    gpuTouchHeld state || gpuRelativeCaptured state

// May the client focused in this slot open the chooser? Not during a press, drag,
// touch or capture, nor over an input method's candidates or an open menu. This runs
// inside a service event, so it only looks.
let private gpuPasteAllows (state: GpuSurfaceState) sid =
    let mutable touched = gpuTouchHeld state
    for i = 0 to TouchSeat.Capacity - 1 do
        if TouchSeat.onSurface state.Touch i sid then touched <- true
    // A contact which holds any frame is a drag, though it is never primary.
    for other = 0 to gpuSurfMax - 1 do
        if TouchSeat.chrome state.Touch other >= 0 then touched <- true
    sid >= 0 && sid = WM.focused state.Desktop && gpuVisible state sid && gpuFocusReady state sid &&
    (match state.Parent with Some p -> p.Focused | None -> true) &&
    not touched && state.GrabSid < 0 && state.DragSid < 0 && state.Buttons = 0 && state.PanelLane < 0 &&
    not (RelativePointer.active state.Relative) && state.Candidate.IsNone && state.PopupBottom = 0

// Measure a contact from this point and the window's box where it is seen, which during
// a glide is not yet its logical origin. A resized axis also takes the extent which is
// seen, as a retained frame may hide the rest; any other keeps its logical one. A glide
// can leave the work area, where no resize is allowed: a resized axis is then cut to it,
// so that the held edge stays, and any other is shifted into it.
let private gpuTouchGrip (state: GpuSurfaceState) index sid part px py =
    let edges = TouchSeat.edges part
    let struct (shownW, shownH) = gpuShownSize state sid
    let struct (lx, ly, mw, mh) = gpuWindowLimits state (gpuSurfGet state sid gpuSurfFlags)
    let axis resized origin shown extent low room =
        if resized then
            let near = max low origin
            struct (near, min (origin + shown) (low + room) - near)
        elif edges <> 0 then struct (gpuClamp origin low (low + room - extent), extent)
        else struct (origin, extent)
    let struct (x, w) = axis (edges &&& 12 <> 0) (gpuShownX state sid) shownW (gpuSurfGet state sid 4) lx mw
    let struct (y, h) = axis (edges &&& 3 <> 0) (gpuShownY state sid) shownH (gpuSurfGet state sid 5) ly mh
    TouchSeat.grip state.Touch index part px py x y w h

// Take hold of a part of the frame, with or without the focus. Whoever holds the
// window already, be it the pointer or a contact, keeps it.
let private gpuTouchHold (state: GpuSurfaceState) lane device slot sid part px py =
    if state.GrabSid <> sid && state.DragSid <> sid &&
       not (RelativePointer.active state.Relative && state.Relative.Slot = sid) then
        let index = TouchSeat.start state.Touch TouchSeat.Chrome lane device slot sid (gpuSurfToken state sid)
        if index >= 0 then
            // As in gpuBeginDrag, before the grip starts withholding sizes.
            if TouchSeat.edges part <> 0 then gpuFlushConfigure state sid
            TouchSeat.place state.Touch index px py
            gpuTouchGrip state index sid part px py
            if TouchSeat.isDrag part then state.Prism.Kick <- true

// Move or resize by the whole way from the grip, so that lost positions, limits and
// a change of direction cannot shift the window under the contact.
let private gpuTouchDrag (state: GpuSurfaceState) index px py =
    let c = TouchSeat.contact state.Touch index
    let sid = c.Surface
    let edges = TouchSeat.edges c.Part
    if c.Moved && gpuPrismManaged state sid then
        // A shortcut has just tiled or snapped it, so the layout owns it again.
        gpuTouchFinish state index TouchSeat.Cancel (int64 (cycles ()))
    elif c.Moved || px <> c.GripX || py <> c.GripY then
        if not c.Moved then
            c.Moved <- true
            // Even a move to the logical origin has to leave the point of rest.
            state.Prism.Kick <- true
            let struct (left, title, _) = frameInsets ()
            let outer = gpuPrismOuter state sid
            let from = PrismLayout.bounds (gpuShownX state sid - left) (gpuShownY state sid - title) outer.W outer.H
            gpuPrismDetach state sid from (edges <> 0) c.GripX c.GripY c.GripX c.GripY |> ignore
            // The layout may also have placed the window since the DOWN, or a new frame
            // may have changed what is seen of it.
            gpuTouchGrip state index sid c.Part c.GripX c.GripY
            // A live resize shows its whole target, even one of the size already granted.
            if edges <> 0 && gpuRetained state sid then
                gpuPrismUnretain state.Prism sid
                gpuProject state sid
                gpuSurfComposeSlot state sid
        let dx = px - c.GripX
        let dy = py - c.GripY
        if edges = 0 then gpuWindowMoveLocked state sid (c.Left + dx) (c.Top + dy)
        else
            let flags = gpuSurfGet state sid gpuSurfFlags
            let area = gpuWindowLimits state flags
            let struct (lx, ly, mw, mh) = area
            let limited = gpuDesktopNegotiatesSize state flags
            // An axis without a held edge keeps its extent, whatever that is.
            let wide = edges &&& 12 <> 0
            let tall = edges &&& 3 <> 0
            let roomX = if edges &&& 4 <> 0 then c.Left + c.Width - lx else lx + mw - c.Left
            let roomY = if edges &&& 1 <> 0 then c.Top + c.Height - ly else ly + mh - c.Top
            let maxW = if not wide then 0 elif limited then min CompositWire.MaxContentWidth roomX else roomX
            let maxH = if not tall then 0 elif limited then min CompositWire.MaxContentHeight roomY else roomY
            let struct (x, y, w, h) =
                Composit.ResizeGeometry.resize (uint32 edges) c.Left c.Top c.Width c.Height dx dy
                    (if wide then CompositWire.MinContent else 1) (if tall then CompositWire.MinContent else 1) maxW maxH
            if gpuWindowFits state area (gpuMarking state sid).IsSome 0 x y w h then
                gpuWindowGeometry state sid 0 x y w h |> ignore

// A later event of a contact which holds a frame. The window hears of nothing but a
// new size, and the pointer, its hover and the focus take no part.
let private gpuTouchChrome (state: GpuSurfaceState) index px py phase stamp =
    let c = TouchSeat.contact state.Touch index
    let sid = c.Surface
    if c.Token <> gpuSurfToken state sid then TouchSeat.release state.Touch index
    else
        let part = c.Part
        if phase <> TouchSeat.Cancel then
            TouchSeat.place state.Touch index px py
            if TouchSeat.isDrag part then gpuTouchDrag state index px py
        // The drag itself may have ended the contact.
        if TouchSeat.ends phase && c.Kind = TouchSeat.Chrome then
            let dropped = c.Moved && part = TouchSeat.Title
            if c.Moved && TouchSeat.edges part <> 0 then gpuViewport state sid
            gpuTouchFinish state index phase stamp
            if phase = TouchSeat.Up then
                if dropped then
                    let struct (left, title, border) = frameInsets ()
                    let from =
                        PrismLayout.bounds (c.Left - left) (c.Top - title) (c.Width + left + border) (c.Height + title + border)
                    gpuPrismDrop state sid from px py
                // A button acts only if it is still what lies under the contact.
                elif not (TouchSeat.isDrag part) && gpuWindowHit state px py = sid && gpuChromePart state sid px py = part then
                    if part = TouchSeat.CloseButton then gpuQueueClose state sid
                    elif part = TouchSeat.MaximizeButton then gpuWindowFullscreen state sid
                    elif part = TouchSeat.MinimizeButton then gpuWindowMinimize state sid
            gpuCursorRefresh state ()

let private gpuTouchLocal (state: GpuSurfaceState) sid px py = gpuContentPoint state sid px py

let private gpuTouchPress (state: GpuSurfaceState) lane device slot sid native px py stamp =
    // The focus-in goes first. A nested desktop may do without the focus.
    if gpuContentAt state sid px py && gpuFocusReady state sid && gpuPointerReady state sid &&
       (native || sid = WM.focused state.Desktop) then
        let kind = if native then TouchSeat.Native else TouchSeat.Primary
        let token = gpuSurfToken state sid
        let index = TouchSeat.start state.Touch kind lane device slot sid token
        if index >= 0 then
            let struct (x, y) = gpuTouchLocal state sid px py
            TouchSeat.place state.Touch index x y
            let sent =
                if native then gpuTouchSend state index TouchSeat.Down stamp
                else DeliveryClient.primary (gpuEventTarget state sid) token x y 1 stamp
            // The destination saw nothing, so there is nothing to end.
            if not sent then TouchSeat.release state.Touch index

let private gpuTouchDown (state: GpuSurfaceState) lane device slot px py stamp =
    let busy = gpuTouchBusy state
    if shellCapturesAt state px py then
        if not busy then
            let index = TouchSeat.start state.Touch TouchSeat.Panel lane device slot (-1) (-1)
            if index >= 0 then
                TouchSeat.place state.Touch index px py
                gpuPanelButton state px py true
    else
        if not busy then
            match state.Overlay with
            | Some ov when ov.Dismiss () -> gpuComposeOverlay state ov
            | _ -> ()
        let sid = gpuWindowHit state px py
        // A nested desktop gets its contact even if the focus must stay elsewhere.
        // An ordinary window is only pressed with the focus.
        let acts = not busy && TouchSeat.mayFocus state.Touch (WM.focused state.Desktop) sid
        if sid < 0 then
            if acts then gpuWindowFocus state -1
        // While a contact holds the frame, others leave the whole window alone.
        elif TouchSeat.chrome state.Touch sid < 0 then
            let flags = gpuSurfGet state sid gpuSurfFlags
            let focusable = (flags &&& COMP_F_NO_FOCUS) = 0
            let native = (flags &&& COMP_F_NESTED_SEAT) <> 0
            if focusable && acts then gpuWindowFocus state sid
            let part = if focusable then gpuChromePart state sid px py else TouchSeat.NoPart
            if part <> TouchSeat.NoPart then gpuTouchHold state lane device slot sid part px py
            elif native || not busy then gpuTouchPress state lane device slot sid native px py stamp
        gpuCursorRefresh state ()

// The destination is fixed. Only the position within it changes, and outside the
// content that is the nearest visible pixel.
let private gpuTouchMove (state: GpuSurfaceState) index px py stamp =
    let c = TouchSeat.contact state.Touch index
    if c.Kind = TouchSeat.Panel then
        TouchSeat.place state.Touch index px py
        match state.Layer, state.Overlay with
        | Some layer, _ -> Shell.panelMove layer px py
        | None, Some ov -> if ov.Move px py then gpuComposeOverlay state ov
        | None, None -> ()
    elif gpuPointerReady state c.Surface then
        let struct (x, y) = gpuTouchLocal state c.Surface px py
        TouchSeat.place state.Touch index x y
        // A full queue loses this position, but the end carries the last one.
        if c.Kind = TouchSeat.Native then gpuTouchSend state index TouchSeat.Move stamp |> ignore
        elif gpuFocusReady state c.Surface then
            DeliveryClient.pointer (gpuEventTarget state c.Surface) x y 1 stamp false

let private gpuTouchEnd (state: GpuSurfaceState) index px py phase stamp =
    let c = TouchSeat.contact state.Touch index
    let held = c.Kind <> TouchSeat.Native
    if c.Kind = TouchSeat.Panel && phase = TouchSeat.Up then
        TouchSeat.release state.Touch index
        gpuPanelButton state px py false
    else
        if phase = TouchSeat.Up && gpuPointerReady state c.Surface then
            let struct (x, y) = gpuTouchLocal state c.Surface px py
            TouchSeat.place state.Touch index x y
        gpuTouchFinish state index phase stamp
    // Put the hover back where the pointer is.
    if held && state.PointerOn && state.GrabSid < 0 && state.DragSid < 0 then
        match state.Layer, state.Overlay with
        | Some layer, _ -> Shell.panelMove layer state.PointerX state.PointerY
        | None, Some ov -> if ov.Move state.PointerX state.PointerY then gpuComposeOverlay state ov
        | None, None -> ()
        gpuPointerDeliver state stamp false
    gpuCursorRefresh state ()

// One contact event in pixels of this desktop, from a device or its parent.
let private gpuTouchInput (state: GpuSurfaceState) lane device slot phase px py stamp =
    gpuNoteInput state stamp
    let index = TouchSeat.find state.Touch lane device slot
    let x = gpuClamp px 0 (state.Width - 1)
    let y = gpuClamp py 0 (state.Height - 1)
    if phase = TouchSeat.Down then
        // A second DOWN without an UP neither retargets nor presses again.
        // Nor does a new contact reach what the chooser covers, be it content or a frame.
        if index < 0 && x = px && y = py && not (PasteDesktop.active state.Paste) then
            gpuTouchDown state lane device slot x y stamp
    elif index >= 0 && (TouchSeat.contact state.Touch index).Kind = TouchSeat.Chrome then
        if phase = TouchSeat.Move || TouchSeat.ends phase then gpuTouchChrome state index x y phase stamp
    elif index >= 0 then
        if phase = TouchSeat.Move then gpuTouchMove state index x y stamp
        elif TouchSeat.ends phase then gpuTouchEnd state index x y phase stamp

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

// The wake for direct fronts, or Never without any. It handles the revocation itself
// and then counts as a timer wake, which consumes no message and only plans work.
let private gpuImageWait (state: GpuSurfaceState) (input: GpuReceive) : Event =
    match state.ImageWatch with
    | Never -> Never
    | watch ->
        gpuRecv input Loop.Timer (Wrap(watch, fun value ->
            gpuImagesRevoked state
            value))

// Spare launcher service sources, so that a change rarely needs a larger set.
[<Literal>]
let private gpuServiceSlots = 8

/// Replace every source from first on. The caller made the array large enough.
let private gpuSetServices (input: GpuReceive) (events: Event[]) first (services: ResizeArray<Event>) =
    for i = first to events.Length - 1 do
        let n = i - first
        events.[i] <- if n < services.Count then gpuRecv input i services.[n] else Never

// Control records must be retried when the receiving app makes room, even
// when neither the pointer nor the clock causes another compositor wake.
let private gpuControlWait (state: GpuSurfaceState) (input: GpuReceive) controls =
    let mutable extra = if state.FenceMask = 0 then Never else gpuRecv input Loop.FenceSource (gpuFenceEvent state.FenceEpoch)
    let mutable due = deadlineNever
    let mutable mask = state.FenceMask
    while mask <> 0 do
        let sid = gpuFirstSlot mask
        mask <- mask &&& (mask - 1)
        due <- deadlineEarliest due (kRdDeadline state.Surfaces (gpuSurfOff sid gpuSurfFenceDeadline))
    let owed = TouchSeat.owed state.Touch
    mask <- (controls &&& 255) ||| owed
    while mask <> 0 do
        let sid = gpuFirstSlot mask
        mask <- mask &&& (mask - 1)
        let pending = gpuSurfGet state sid gpuSurfDelivery
        let words =
            if pending &&& (DeliveryWire.FocusOut ||| DeliveryWire.FocusIn) = DeliveryWire.FocusIn && gpuHasAdapter state sid then
                DeliveryClient.focusWords
            else DeliveryWire.waitWords pending (gpuConfigDeferred state sid)
        let words = if owed &&& (1 <<< sid) <> 0 then max words (1 + COMP_EV_TOUCH_SIZE / 4) else words
        if words > 0 && gpuSurfGet state sid 0 = 1 && gpuSurfGet state sid 7 > 0 then
            let tx = gpuEventRing state sid
            extra <- Choose(gpuRecv input (Loop.ControlBase - sid) (EndpointWritable(tx, words)), extra)
    match gpuImageWait state input with
    | Never -> ()
    | revoked -> extra <- Choose(revoked, extra)
    struct (extra, due)

let private gpuClientSurfaces (state: GpuSurfaceState) owner =
    let mutable count = 0
    for i = 0 to gpuSurfMax - 1 do
        if gpuSurfMine state i owner = 1 then count <- count + 1
    count

let private gpuLegacyRequest (state: GpuSurfaceState) (port: GpuServerPort) owner length (payload: KPtr) =
    let op = kRd32 payload 0<bytes>
    if op = GPU_SURF_CREATE && length >= 20 then
        if canCreate port.Grant false (gpuClientSurfaces state owner) then
            let sid = gpuSurfCreate state owner (kRd32 payload 4<bytes> + port.X) (kRd32 payload 8<bytes> + port.Y) (kRd32 payload 12<bytes>) (kRd32 payload 16<bytes>)
            gpuSurfToken state sid
        else -1
    elif op = GPU_SURF_MOVE && length >= 16 then
        let sid = gpuSurfResolve state owner (kRd32 payload 4<bytes>) 0
        gpuSurfMove state owner sid (kRd32 payload 8<bytes>) (kRd32 payload 12<bytes>)
    elif op = GPU_SURF_DESTROY && length >= 8 then
        gpuSurfDestroy state owner (gpuSurfResolve state owner (kRd32 payload 4<bytes>) 0)
    elif port.Grant = Grant.Demo && op = GPU_DEMO_REAPED then state.Reaped
    elif port.Grant = Grant.Demo && op = GPU_DEMO_REPORT then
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

// Same lane and ownership rules as app presentation, with disjoint damage.
let private gpuDecodeDamage (q: Graphics.Regions) w h boxes =
    gpuRegionClear boxes
    let mutable valid = q.A <> 0L
    let mutable finished = false
    let add word =
        if word = 0L then finished <- true
        elif valid then
            let x0 = int word &&& 65535
            let y0 = int (word >>> 16) &&& 65535
            let x1 = int (word >>> 32) &&& 65535
            let y1 = int (word >>> 48) &&& 65535
            valid <- not finished && x0 < x1 && y0 < y1 && x1 <= w && y1 <= h
            if valid then gpuRegionAdd boxes x0 y0 x1 y1
    add q.A; add q.B; add q.C; add q.D; add q.E
    valid

// Read the header of a layered frame: struct (valid, lease key or 0, app width, app
// height, visible parts as slices without handles). The sender may still write to
// the frame, so every word is read once and only the checked copy is used. Its
// pixels need no trust.
let private gpuReadScene buf w h replace : struct (bool * int * int * int * int[]) =
    let size = w * h * 4
    let length = bufLen buf
    if length - size < gpuSceneHeader || length > gpuSceneMaxBytes || length > bufCap buf then
        struct (false, 0, 0, 0, [||])
    else
        let word i = bufRd32 buf (size + i * 4)
        let extent = word 4
        let count = word 5
        let key = word 6
        let aw = extent &&& 65535
        let ah = (extent >>> 16) &&& 65535
        let app = renderGpu1TargetBytes aw ah
        let mutable valid =
            word 0 = gpuSceneMagic && word 1 = gpuSceneVersion && word 2 = length &&
            word 3 = (w ||| (h <<< 16)) && word 7 = 0 && app > 0 &&
            count >= 0 && count <= Slices.Capacity && (key = 0 || (replace && key > 0)) &&
            length = size + gpuSceneHeader + (if replace && key = 0 then app else 0)
        let layers = if valid then Array.zeroCreate<int> (count * Slices.Fields) else [||]
        // Visible parts of one desktop are disjoint. Bounding their total area
        // is enough to bound the work.
        let mutable area = w * h
        let mutable i = 0
        while valid && i < count do
            let p = i * Slices.Fields
            for pair = 0 to 2 do
                let value = word (gpuSceneRects + i * 3 + pair)
                layers.[p + 1 + pair * 2] <- value &&& 65535
                layers.[p + 2 + pair * 2] <- (value >>> 16) &&& 65535
            layers.[p + 7] <- aw
            layers.[p + 8] <- ah
            let rw = layers.[p + 5]
            let rh = layers.[p + 6]
            valid <-
                rw > 0 && rh > 0 && rw <= aw && rh <= ah && rw <= w && rh <= h &&
                layers.[p + 1] <= aw - rw && layers.[p + 2] <= ah - rh &&
                layers.[p + 3] <= w - rw && layers.[p + 4] <= h - rh
            if valid then
                area <- area - rw * rh
                valid <- area >= 0
            i <- i + 1
        struct (valid, key, aw, ah, layers)

// Import the application pixels at this offset: a private frozen copy and, if a
// render worker draws it in time, a GPU image. None = no memory. The line reports
// only a new, finished GPU image, under the name the provider chose.
let private gpuImportChild (state: GpuSurfaceState) owner sid serial buf offset aw ah rects : ChildScene option =
    let started = nowUs ()
    let struct (backing, pixelOffset, image) =
        NativeRender.uploadPixels Rbt.Renderer.RenderStream.opaqueImage state.SceneLane buf offset aw ah
    if state.SceneLane.IsSome then
        state.MaxWorkerUs <- max state.MaxWorkerUs (int64 (nowUs () - started))
    if backing = noFrozenBuf then None
    else
        if image <> 0 then
            state.SceneUploads <- state.SceneUploads + 1
            let frame = gpuSurfGet state sid gpuSurfScenes + 1
            gpuSurfSet state sid gpuSurfScenes frame
            if frame = 1 || frame % 512 = 0 then
                putS "[NEST-GPU] virgl scene title="
                putS state.Clients.[owner - 1].Port.AppTitle
                putS " rects="
                putd rects
                putS " frame="
                putd frame
                nl ()
        Some { ChildSource = FrozenPixels (backing, pixelOffset); ChildW = aw; ChildH = ah
               ChildSerial = serial; ChildImage = image }

// The lease that a scene names, if this same connection's render session issued it
// at this size and the device still has the image.
let private gpuFindLease (state: GpuSurfaceState) owner key aw ah : RenderLease option =
    match state.Clients.[owner - 1].Render with
    | Some session when session.Serving ->
        match renderLeaseFind session.Leases key aw ah with
        | Some lease when vgpuImageFits lease.LeaseImage aw ah -> Some lease
        | _ -> None
    | _ -> None

// Reports each finished image once, when a frame first commits it.
let private gpuReportLease (state: GpuSurfaceState) owner (lease: RenderLease) rects =
    if not lease.LeaseShown then
        lease.LeaseShown <- true
        putS "[NEST-3D] virgl title="
        putS state.Clients.[owner - 1].Port.AppTitle
        putS " appFrame="
        putd lease.LeaseSerial
        putS " serial="
        putd lease.LeaseSerial
        putS " size="
        putd lease.LeaseW
        putS "x"
        putd lease.LeaseH
        putS " rects="
        putd rects
        nl ()

// The checked damage of a frame from a recursive presenter, or null to refuse it.
let private gpuNestedDamage (state: GpuSurfaceState) sid (q: Graphics.Regions) =
    if sid < 0 || q.Serial <> gpuSurfGet state sid gpuSurfSerial then kptrNull
    else
        let struct (w, h) = gpuBufferSize state sid
        let boxes = kAdd (gpuDamageStorage state.Surfaces) (3 * gpuRegionBytes)
        if gpuSurfFits (WireIpc.handle q.Image) (w * 4) w h && gpuDecodeDamage q w h boxes then boxes else kptrNull

let private gpuNestedShow (state: GpuSurfaceState) sid buf layers change boxes =
    let struct (w, _) = gpuBufferSize state sid
    if gpuSurfGet state sid 9 <> 0 then
        gpuSurfCancelPending state sid
        gpuSurfSet state sid gpuSurfAwaitFrame 1
    gpuSurfShowWith state true 0 layers change sid buf (w * 4) 0 0 0 0 boxes

// A flat frame, perhaps with local GPU slices. Whatever follows its pixels is not read.
let private gpuNestedPresent (state: GpuSurfaceState) owner sender (q: Graphics.Regions) =
    let buf = WireIpc.handle q.Image
    // Consume GPU slices even if the frame is stale. Only a frame which came
    // from this sender, and is now held here, has any.
    let layers = FrameLayers.take buf sender
    let sid = gpuSurfResolve state owner q.Sid 1
    let boxes = gpuNestedDamage state sid q
    if kIsNull boxes then
        gpuSurfRelease state buf
        FrameLayers.release layers
        0
    else
        gpuNestedShow state sid buf layers DetachChild boxes
        1

// Is this child still the one which a placement of this size and serial means? The
// session must still have the lease of a leased one.
let private gpuChildPlaceable (state: GpuSurfaceState) owner serial aw ah (child: ChildScene) =
    child.ChildSerial = serial && child.ChildW = aw && child.ChildH = ah &&
    (match child.ChildSource with
     | FrozenPixels _ -> true
     | LeasedImage key ->
         match gpuFindLease state owner key aw ah with
         | Some lease -> lease.LeaseImage = child.ChildImage
         | None -> false)

// Commit a layered frame: new application content, or new places for the content
// already here. Its base has a hole, so without the content refuse all of it. A
// refusal leaves the current front as it is.
let private gpuNestedScene (state: GpuSurfaceState) owner replace (q: Graphics.Regions) =
    let buf = WireIpc.handle q.Image
    let sid = gpuSurfResolve state owner q.Sid 1
    let boxes = gpuNestedDamage state sid q
    let struct (change, layers) =
        if kIsNull boxes then struct (None, [||])
        else
            let struct (w, h) = gpuBufferSize state sid
            let struct (valid, key, aw, ah, layers) = gpuReadScene buf w h replace
            let rects = layers.Length / Slices.Fields
            let change =
                if not valid then None
                elif not replace then
                    match state.Children.[sid] with
                    | Some child when gpuChildPlaceable state owner q.Serial aw ah child ->
                        state.SceneReuses <- state.SceneReuses + 1
                        Some KeepChild
                    | _ -> None
                elif key > 0 then
                    match gpuFindLease state owner key aw ah with
                    | Some lease ->
                        // This reference outlives the lease.
                        bufRetain lease.LeaseImage
                        gpuReportLease state owner lease rects
                        Some (AttachChild { ChildSource = LeasedImage key; ChildW = aw; ChildH = ah
                                            ChildSerial = q.Serial; ChildImage = lease.LeaseImage })
                    | None -> None
                else
                    match gpuImportChild state owner sid q.Serial buf (w * h * 4 + gpuSceneHeader) aw ah rects with
                    | Some child -> Some (AttachChild child)
                    | None -> None
            struct (change, layers)
    match change with
    | Some next ->
        gpuNestedShow state sid buf layers next boxes
        1
    | None ->
        gpuSurfRelease state buf
        0

// The size was checked against the device's record. There is no CPU fence:
// an image is complete before its producer receives the capability.
let private gpuSurfShowImage (state: GpuSurfaceState) sid buf stride dx dy dw dh =
    let skipped = gpuSurfGet state sid 9 <> 0
    gpuSurfCancelPending state sid
    gpuSurfShowWith state false 1 [||] DetachChild sid buf stride dx dy (if skipped then 0 else dw) dh kptrNull

let private gpuTypedPresent (state: GpuSurfaceState) owner (q: Graphics.Frame) =
    let buf = WireIpc.handle q.Image
    let sid = gpuSurfResolve state owner q.Sid 1
    let image = Drawing.isImage buf
    let result =
        if sid < 0 then 0
        else
            let serial = gpuSurfGet state sid gpuSurfSerial
            let stride = q.Stride
            let x = q.Dx
            let y = q.Dy
            let dw = q.Dw
            let dh = q.Dh
            if q.Serial = serial then
                let struct (w, h) = gpuBufferSize state sid
                if not (damageFits w h x y dw dh) then 0
                elif image then
                    gpuWatchImages state
                    if stride = w * 4 && vgpuImageFits buf w h then
                        gpuSurfShowImage state sid buf stride x y dw dh
                        1
                    else
                        gpuUnwatchImages state
                        0
                elif not (gpuSurfFits buf stride w h) then 0
                else gpuSurfSubmit state sid buf stride 0 x y dw dh
            elif q.Serial >= 0 && q.Serial < serial &&
                 gpuDesktopNegotiatesSize state (gpuSurfGet state sid gpuSurfFlags) &&
                 stride > 0 && (stride &&& 3) = 0 then
                // This frame is for superseded geometry. Check that the
                // rectangle could fit its grant, not the new window size.
                let w = gpuMin CompositWire.MaxContentWidth (stride / 4)
                // A token says nothing about its old height. It is only released.
                let h = if image then CompositWire.MaxContentHeight else gpuMin CompositWire.MaxContentHeight (bufCap buf / stride)
                if h > 0 && damageFits w h x y dw dh then 2 else 0
            else 0
    // Rejected or superseded frames cannot replace either retained buffer.
    if result <> 1 then gpuSurfRelease state buf
    result


let private gpuOpenWindow (state: GpuSurfaceState) (port: GpuServerPort) donor owner (q: Graphics.OpenWindow) =
    // Resolve popup parents only on the requesting factory lane.
    let parent = if q.Placement > 0 then gpuSurfResolve state owner (q.Placement - 1) 1 else -1
    let allowedParent = q.Placement <= 0 || (port.Grant = Grant.WindowFactory && parent >= 0 && (q.Flags &&& COMP_F_NO_FOCUS) <> 0)
    if allowedParent && endpointReceiverForSend port.Output = donor && canCreate port.Grant true (gpuClientSurfaces state owner) then
        let flags = if port.Marking.IsSome then q.Flags ||| COMP_F_DECORATED else q.Flags
        let sid = gpuWindowCreate state owner port parent flags q
        if sid >= 0 && Server.opened state.Desktop then
            for s = 0 to gpuSurfMax - 1 do
                if s <> sid && gpuSurfOk state s = 1 && gpuSurfGet state s gpuSurfWindow = 1 && not (gpuPrismManaged state s) then
                    let lane = state.Clients.[gpuSurfGet state s 7 - 1].Port
                    gpuWindowAction state s CompositWire.Sibling lane.X lane.Y |> ignore
            gpuSurfFlushDirty state
        gpuSurfToken state sid
    else -1

let private gpuWindowControl (state: GpuSurfaceState) owner command =
    match command with
    | Graphics.Move (token, x, y) ->
        let sid = gpuSurfResolve state owner token 1
        if sid < 0 || gpuSurfGet state sid gpuSurfFull <> 0 || gpuPrismManaged state sid then 0
        else
            gpuWindowMoveLocked state sid x y
            gpuSurfFlushDirty state
            1
    | Graphics.Resize (token, w, h) ->
        let sid = gpuSurfResolve state owner token 1
        if sid < 0 then 0
        elif w = gpuSurfGet state sid 4 && h = gpuSurfGet state sid 5 then
            gpuQueueConfigure state sid
            gpuFlushConfigure state sid
            1
        elif not (gpuWindowResizable state sid) || gpuPrismManaged state sid then 0
        else
            let rc = gpuWindowResizeLocked state sid w h
            // The client asked, so answer it even if its grant is fixed.
            if rc = 1 && gpuFixedProjection state sid then gpuQueueConfigure state sid
            gpuSurfFlushDirty state
            rc
    | Graphics.SetTitle (token, title) when title.Length >= 0 && title.Length <= 40 ->
        let sid = gpuSurfResolve state owner token 1
        if sid < 0 then 0
        else
            let len = title.Length
            let chars = Array.zeroCreate<char> len
            let mutable i = 0
            while i < len do
                let word =
                    match i / 8 with
                    | 0 -> title.A
                    | 1 -> title.B
                    | 2 -> title.C
                    | 3 -> title.D
                    | _ -> title.E
                let b = int (word >>> (8 * (i % 8))) &&& 255
                chars.[i] <- if b >= 32 && b < 127 then char b else ' '
                i <- i + 1
            state.Titles.[sid] <- System.String(chars)
            state.WindowsChanged <- true
            if gpuDecorated state sid then
                gpuSurfComposeSlot state sid
                gpuSurfFlushDirty state
            1
    | _ -> 0

let private gpuReap (state: GpuSurfaceState) slot disconnected =
    let client = state.Clients.[slot]
    let port = client.Port
    client.Retired <- true
    Option.iter (gpuPasteClose state.Paste) client.Paste
    gpuCliDropSurfaces state (slot + 1)
    Option.iter gpuRenderClose client.Render
    gpuCloseServerPort port
    // Closing the lane may have destroyed a frame we had yet to read.
    FrameLayers.sweep ()
    if state.ReapWaiter = slot + 1 then state.ReapWaiter <- 0
    if disconnected && client.Sender > 0 then
        if port.Grant = Grant.Demo then
            state.Reaped <- state.Reaped + 1
            if state.ReapWaiter <> 0 then
                let waiter = state.Clients.[state.ReapWaiter - 1]
                state.ReapWaiter <- 0
                if not waiter.Retired then endpointTrySendTo waiter.Port.Response waiter.Sender (state.Reaped + 2) |> ignore
        putS "[GPU-P] client "
        putd slot
        putS " gone: surfaces destroyed, bufs released\n"

// The lease identifies one input session: one grant of focus with one source. A
// late paint cannot resurrect an old panel after a blur/refocus or switch.
let private gpuCandidate (state: GpuSurfaceState) owner (q: Graphics.CandidateFrame) =
    let sid = gpuSurfResolve state owner q.Sid 1
    let image = WireIpc.handle q.Image
    let w = q.Width
    let h = q.Height
    let valid =
        sid >= 0 && sid = WM.focused state.Desktop && gpuFocusReady state sid &&
        gpuVisible state sid && gpuHasAdapter state sid &&
        (match state.Parent with Some parent -> parent.Focused | None -> true) &&
        SourceSeat.authorizes state.InputSeat q.Lease &&
        q.Serial = gpuSurfGet state sid gpuSurfSerial &&
        WindowWire.tag q.Caret = WindowWire.caretTag &&
        WindowWire.width q.Caret > 0 && WindowWire.height q.Caret > 0 &&
        damageFits (gpuSurfGet state sid 4) (gpuSurfGet state sid 5)
            (WindowWire.x q.Caret) (WindowWire.y q.Caret) (WindowWire.width q.Caret) (WindowWire.height q.Caret) &&
        w > 0 && h > 0 && w <= ImeWire.maxWidth && h <= ImeWire.maxHeight &&
        gpuSurfFits image (w * 4) w h
    // Only a fully authorized request learns the available size.
    let room = if valid then max (gpuPanelAbove state sid q.Caret) (gpuPanelBelow state sid q.Caret) else 0
    let maxW = min ImeWire.maxWidth state.Width
    if not valid then
        gpuSurfRelease state image
        0
    elif w > maxW || h > max room (min 100 state.Height) then
        gpuSurfRelease state image
        // Leave the gap when possible, but always budget a compact row.
        let budget = max 100 (room - gpuPanelGap)
        let maxH = min ImeWire.maxHeight (min state.Height budget)
        (maxW <<< 14) ||| maxH
    else
        let panel =
            { Slot = sid; Image = image; Caret = q.Caret; Width = w; Height = h; X = 0; Y = 0 }
        gpuPlacePanel state panel
        let old = state.Candidate
        state.Candidate <- Some panel
        match old with
        | Some previous ->
            if previous.X <> panel.X || previous.Y <> panel.Y || previous.Width <> w || previous.Height <> h then
                gpuPanelDamage state previous
            gpuSurfRelease state previous.Image
        | None -> ()
        gpuPanelDamage state panel
        gpuSurfFlushDirty state
        1

// Capture belongs to the exact focused window named by the request. A nested
// output has only absolute parent coordinates, so it always answers 0.
let private gpuRelativePointer (state: GpuSurfaceState) owner token serial operation =
    let now = int64 (nowUs ())
    let captured = RelativePointer.active state.Relative
    state.Relative <- RelativePointer.expire now state.Relative
    let sid = if state.Parent.IsSome then -1 else gpuSurfResolve state owner token 1
    let result =
        if sid < 0 || serial <> gpuSurfGet state sid gpuSurfSerial then 0
        elif operation = RelativePointer.Release then
            let struct (next, rc) = RelativePointer.release now owner token serial state.Relative
            state.Relative <- next
            rc
        else
            let eligible =
                sid = WM.focused state.Desktop && gpuFocusReady state sid && gpuVisible state sid &&
                (gpuSurfGet state sid gpuSurfFlags &&& COMP_F_NO_FOCUS) = 0
            if operation = RelativePointer.Acquire then
                let allowed =
                    eligible && not (PasteDesktop.active state.Paste) &&
                    not (gpuConfigPending state sid) && state.DragSid < 0 && not (gpuTouchHeld state) &&
                    TouchSeat.chrome state.Touch sid < 0 && (state.GrabSid < 0 || state.GrabSid = sid) &&
                    state.PopupBottom = 0 && not (shellCaptures state state.PointerY)
                let struct (next, rc) =
                    RelativePointer.acquire now (int64 (cycles ())) allowed owner sid token serial state.Relative
                state.Relative <- next
                rc
            elif operation = RelativePointer.Poll then
                if not eligible then state.Relative <- RelativePointer.revokeSlot sid state.Relative
                let struct (next, reply) = RelativePointer.poll now owner token serial state.Relative
                state.Relative <- next
                reply
            else 0
    if captured <> RelativePointer.active state.Relative then
        gpuCursorRefresh state ()
        gpuSurfFlushDirty state
    result

let private gpuRequest (state: GpuSurfaceState) (port: GpuServerPort) sender owner grant request =
    match request with
    | Some (Graphics.Open q) when q.Placement = 0 || q.Placement = -1 ->
        gpuOpenWindow state port sender owner q
    | Some (Graphics.Create q) when port.Grant = Grant.WindowFactory && (q.Placement = -1 || q.Placement > 0) ->
        gpuOpenWindow state port sender owner q
    | Some (Graphics.Open _) | Some (Graphics.Create _) -> -1
    | Some (Graphics.Brightness v) ->
        match state.Display with
        | Some panel when port.Grant = Grant.Display -> panel.Brightness v
        | _ -> -1
    | Some (Graphics.Destroy token) ->
        let sid = gpuSurfResolve state owner token 1
        if sid >= 0 then gpuWindowDrop state sid else 0
    | Some (Graphics.Candidate frame) when port.CanPresentCandidates -> gpuCandidate state owner frame
    | Some (Graphics.DismissCandidate token) when port.CanPresentCandidates && grant = 0 ->
        let sid = gpuSurfResolve state owner token 1
        if sid < 0 then 0
        else
            gpuDismissPanel state sid
            gpuSurfFlushDirty state
            1
    | Some (Graphics.Present frame) when hasEvents port.Grant -> gpuTypedPresent state owner frame
    | Some (Graphics.PresentRegions regions) when hasEvents port.Grant -> gpuNestedPresent state owner sender regions
    | Some (Graphics.ReplaceRegions regions) when port.Grant = Grant.Desktop -> gpuNestedScene state owner true regions
    | Some (Graphics.PlaceRegions regions) when port.Grant = Grant.Desktop -> gpuNestedScene state owner false regions
    | Some (Graphics.RelativePointer (token, serial, operation)) when grant = 0 && port.Grant = Grant.WindowFactory ->
        gpuRelativePointer state owner token serial operation
    | Some command when grant = 0 && hasEvents port.Grant -> gpuWindowControl state owner command
    | _ -> gpuSurfRelease state grant; 0

let private gpuServe (state: GpuSurfaceState) owner length =
    let client = state.Clients.[owner - 1]
    let port = client.Port
    // The actor selects the action, but only the adapter can authorize a
    // read into the fixed 64-byte record area.
    if length >= 0 && length <= 64 && length &&& 3 = 0 then
        let sender = endpointSenderForRecv port.Request
        let replyTo = endpointReceiverForSend port.Response
        if length = 0 then
            if sender > 0 && sender = replyTo && client.Sender = 0 then
                client.Sender <- sender
                if port.Grant = Grant.Demo then state.Connected <- state.Connected + 1
                endpointTrySendTo port.Response sender 3 |> ignore
        else
            let payload = kAdd state.Surfaces 2048<bytes>
            let struct (status, grant) = endpointReadRecordBuf port.Request payload (length * 1<bytes>)
            if status = 1 then
                if client.Sender <= 0 || replyTo <> client.Sender || sender <> client.Sender then
                    gpuSurfRelease state grant
                else
                    let op = kRd32 payload 0<bytes>
                    let rc =
                        if length >= 12 && kRd64 payload 0<bytes> = Graphics.RequestCodec.abi then
                            gpuRequest state port sender owner grant (GpuFrames.decode payload length grant)
                        elif op = GPU_SURF_CREATE && port.Grant <> Grant.Framebuffer && port.Grant <> Grant.Demo then
                            gpuSurfRelease state grant
                            -1
                        elif port.Grant = Grant.Display then
                            gpuSurfRelease state grant
                            -1
                        elif op = GPU_SURF_PRESENT && length >= 20 && kRd32 payload 8<bytes> = grant then
                            let sid = gpuSurfResolve state owner (kRd32 payload 4<bytes>) 0
                            gpuSurfPresent state owner sid grant (kRd32 payload 12<bytes>) (kRd32 payload 16<bytes>)
                        elif op = GPU_SURF_PRESENT_ZC && port.Grant = Grant.Framebuffer && length >= 24 && (grant = 0 || kRd32 payload 12<bytes> = grant) then
                            // A framebuffer grant is a window, not scanout authority.
                            // The raw texture ID is ignored: only the attached buffer
                            // is presented, and a request without one is rejected.
                            let sid = gpuSurfResolve state owner (kRd32 payload 4<bytes>) 0
                            gpuSurfPresent state owner sid grant (kRd32 payload 16<bytes>) 0
                        elif grant <> 0 then
                            gpuSurfRelease state grant
                            0
                        else gpuLegacyRequest state port owner length payload
                    // Demo A needs a barrier after B's final queued grant,
                    // not just the death of the client process.
                    if port.Grant = Grant.Demo && op = GPU_DEMO_REAPED && rc = 0 && grant = 0 && state.ReapWaiter = 0 then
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
        gpuProject state sid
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
    let struct (x, y) = SeatClient.configure state.Desktop w h
    state.PointerX <- x
    state.PointerY <- y
    state.DragSid <- -1
    gpuTouchCancelChromes state
    for sid = 0 to gpuSurfMax - 1 do
        if gpuSurfOk state sid = 1 && gpuSurfGet state sid gpuSurfWindow = 1 then
            gpuWindowAction state sid CompositWire.Reflow 0 0 |> ignore
    state.Prism.Reflow <- true
    gpuPrismWork state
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
    gpuProject state sid

let private gpuDisplayResized (state: GpuSurfaceState) w h top store =
    state.Width <- w
    state.Height <- h
    state.Relative <- RelativePointer.revoke state.Relative
    PasteDesktop.resize state.Paste
    Slices.forget state.Covered
    gpuWallpaper state |> ignore
    match state.Overlay with
    | Some ov -> ov.Resize w h
    | None -> ()
    // Defer intermediate window damage until the desktop and console match
    // the new output. Negotiation and retained client buffers stay in place.
    Server.request state.Desktop
    gpuResizeWindows state w h
    Option.iter (gpuPlacePanel state) state.Candidate
    Server.beginFrame state.Desktop
    if state.ApplicationDesktop then gpuSurfComposeBox state 0 0 w h
    else
        gfxDrawDemoScene ()
        gfxDrawDemoFinalFrame ()
        if state.ConSid >= 0 then gpuConReflow state store w top (h - top)
        gpuDrawBox state true 0 0 w h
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
    match state.Display with
    | None -> ()
    | Some display ->
        let struct (w, h) = display.ResizeHint()
        // Leave room for at least one content rectangle below window chrome.
        let struct (_, _, contentW, contentH) = contentLimits w h 0 state.Prism.On COMP_F_DECORATED
        if contentW > 0 && contentH > 0 then
            if state.ConSid < 0 then
                if display.SetMode(w, h) then gpuDisplayResized state w h 0 kptrNull
            else
                let top = gfxLogBandTop h
                let pages = bytesToPagesCeil (int64 w * int64 (h - top) * 4L<bytes>)
                let oldPages = bytesToPagesCeil (int64 gpuFbWidth * int64 gpuConBandH * 4L<bytes>)
                let oldStore = state.ConStore
                let store = if pages = oldPages then oldStore else pageAllocContiguousK (int pages)
                if store = kptrNull then putS "[GPU-P] No resize console memory\n"
                elif display.SetMode(w, h) then
                    gpuDisplayResized state w h top store
                    if store <> oldStore then pageFreeContiguousK oldStore oldPages
                elif store <> oldStore then pageFreeContiguousK store pages

let private gpuSnap state sid direction =
    if sid >= 0 then gpuWindowAction state sid (Server.snapAction direction) 0 0 |> ignore

// Super shortcuts of an opted-in desktop, for either kind of shell and for windows
// framed by a physical output. Super+Shift+Space and Super+F float a window.
let private gpuPrismShortcut (state: GpuSurfaceState) code shift =
    let p = state.Prism
    let ws = if p.On then WM.workspace state.Desktop else -1
    if ws < 0 || ws >= p.Workspaces.Length then false
    else
        let sid = WM.focused state.Desktop
        match code with
        | 20 when not shift -> // T
            let look = Theme.currentAppearance ()
            gpuTune state { look with Tiling = not look.Tiling }
            true
        | 57 | 33 when shift = (code = 57) -> // Shift+Space, F
            if sid >= 0 && gpuPrismTileable state sid then
                PrismLayout.toggleFloating p.Windows.[sid]
                p.Reflow <- true
            true
        | 26 | 27 when not shift -> // [ ]
            PrismLayout.resizeSplit p.Workspaces.[ws] (if code = 26 then -40 else 40)
            p.Reflow <- true
            true
        | 12 | 13 when not shift -> // - =
            let look = Theme.currentAppearance ()
            let gap = gpuClamp (look.Gap + (if code = 12 then -4 else 4)) 0 48
            if gap <> look.Gap then gpuTune state { look with Gap = gap }
            true
        | 50 when not shift -> // M
            let look = Theme.currentAppearance ()
            gpuTune state { look with Motion = not look.Motion }
            true
        | 16 when not shift && sid >= 0 -> // Q
            gpuQueueClose state sid
            true
        | 105 | 106 when not shift && sid >= 0 -> // Left, Right
            if gpuSurfGet state sid gpuSurfFull = 2 then gpuSnap state sid Server.Restore
            if gpuPrismTileable state sid then
                let struct (minW, minH) = gpuPrismMinimum ()
                let edge = if code = 105 then 0 else state.Width - 1
                match PrismLayout.snapPreview p.Workspaces.[ws] edge (state.Height / 2) minW minH with
                | Some b ->
                    PrismLayout.snap p.Windows.[sid] (gpuPrismOuter state sid) b
                    p.Reflow <- true
                | None -> ()
            else gpuSnap state sid (if code = 105 then Server.Left else Server.Right)
            true
        | 103 when not shift && sid >= 0 -> // Up
            gpuSnap state sid Server.Maximize
            true
        | 108 when not shift && sid >= 0 -> // Down
            if gpuPrismTileable state sid && PrismLayout.isSnapped p.Windows.[sid] then
                PrismLayout.restore p.Windows.[sid]
                p.Reflow <- true
            else gpuSnap state sid Server.Restore
            true
        | _ -> false

let private gpuKeyA = 30 // evdev

let private gpuTakeKey (state: GpuSurfaceState) code taken =
    if code >= 0 && code < state.KeysTaken.Length then state.KeysTaken.[code] <- taken

// The open launcher takes presses and repeats. A release follows its press:
// a modifier the window saw go down before the launcher opened must come up.
let private gpuOverlayKey (state: GpuSurfaceState) (ov: HostedOverlay) code value =
    let taken = code >= 0 && code < state.KeysTaken.Length && state.KeysTaken.[code]
    let consumed =
        match ov.Key code (value <> 0) with
        | Some act ->
            gpuOverlayAction state act
            gpuComposeOverlay state ov
            true
        | None -> false
    if value = 1 then
        gpuTakeKey state code consumed
        consumed
    elif value = 0 then
        gpuTakeKey state code false
        taken
    else consumed || taken

let private gpuOverlayShortcut (state: GpuSurfaceState) (ov: HostedOverlay) code value mods =
    let action = SeatClient.hostedKey state.Desktop code value mods
    if action = SeatWire.Suppress then
        if value = 0 then gpuTakeKey state code false
        true
    // Super+Shift+A works under every theme. Otherwise a classic desktop leaves
    // all keys to its windows, except while the settings popup takes them.
    elif action = SeatWire.ShiftShortcut && code = gpuKeyA then
        ov.ToggleAppearance ()
        gpuComposeOverlay state ov
        SeatClient.handled state.Desktop code
        gpuTakeKey state code true
        true
    elif not state.Prism.On then gpuOverlayKey state ov code value
    else
        let dismiss () = if ov.Dismiss () then gpuComposeOverlay state ov
        let toggle () =
            ov.ToggleLauncher ()
            gpuComposeOverlay state ov
        let mutable handled = true
        if action = SeatWire.Cycle then
            dismiss ()
            let next = WM.replacement state.Desktop (WM.focused state.Desktop) (gpuEligible state)
            if next >= 0 then gpuWindowFocus state next
        // Super+Space or Super+D.
        elif action = SeatWire.Shortcut && (code = 57 || code = 32) then toggle ()
        elif action = SeatWire.Shortcut || action = SeatWire.ShiftShortcut then
            match Server.shortcut state.Desktop code (action = SeatWire.ShiftShortcut) with
            | Server.Workspace (ws, move) ->
                dismiss ()
                gpuSwitch state ws move
            | _ when gpuPrismShortcut state code (action = SeatWire.ShiftShortcut) -> dismiss ()
            | _ -> handled <- false
        else handled <- false
        if handled then
            SeatClient.handled state.Desktop code
            // The seat remembers one key. This covers overlapping shortcuts.
            gpuTakeKey state code true
            true
        else gpuOverlayKey state ov code value

let private gpuShortcut (state: GpuSurfaceState) code value mods =
    match state.Layer with
    | None ->
        match state.Overlay with
        | Some ov when state.OverlayKeys -> gpuOverlayShortcut state ov code value mods
        | _ -> false
    | Some layer ->
        let action = SeatClient.hostedKey state.Desktop code value mods
        if action = SeatWire.ShiftShortcut && code = gpuKeyA then
            Shell.toggleAppearance layer
            SeatClient.handled state.Desktop code
            true
        elif action = SeatWire.Suppress || Shell.key layer (uint32 code) (value <> 0) then true
        elif action = SeatWire.Forward then false
        else
            let sid = WM.focused state.Desktop
            let mutable handled = true
            if action = SeatWire.Cycle then
                let next = WM.replacement state.Desktop sid (gpuEligible state)
                if next >= 0 then gpuWindowFocus state next
            elif (action = SeatWire.Shortcut || action = SeatWire.ShiftShortcut) &&
                 gpuPrismShortcut state code (action = SeatWire.ShiftShortcut) then ()
            elif action = SeatWire.Shortcut || action = SeatWire.ShiftShortcut then
                match Server.shortcut state.Desktop code (action = SeatWire.ShiftShortcut) with
                | Server.CloseFocused when sid >= 0 -> gpuQueueClose state sid
                | Server.Snap direction -> gpuSnap state sid direction
                | Server.Workspace (ws, move) -> gpuSwitch state ws move
                | Server.Launcher -> Shell.launcher layer
                | Server.Help -> Shell.toggleHelp layer
                | _ -> handled <- false
            else handled <- false
            if handled then SeatClient.handled state.Desktop code
            handled

// A nested compositor, framed or not, runs its own shortcuts. gpuParentCreate
// always requests this flag. It grants nothing but its own Space chords as keys:
// no input source, session or candidate panel crosses to or from a nested desktop.
let private gpuNestedDesktop (state: GpuSurfaceState) sid =
    sid >= 0 && gpuSurfGet state sid gpuSurfFlags &&& COMP_F_NESTED_SEAT <> 0

// A press of Alt+Tab. The desktop comes before the chooser here, which ends with the
// change of focus. If the desktop does not switch, the chooser takes the key.
let private gpuCycleKey code value mods = value = 1 && code = 15 && mods &&& 0x44 <> 0

// One physical key from the parent of this nested desktop.
let private gpuParentKey (state: GpuSurfaceState) code value stamp mods =
    let shell = state.Prism.On && (state.Layer.IsSome || state.OverlayKeys)
    let nested = gpuNestedDesktop state (WM.focused state.Desktop)
    match SourceSeat.route state.InputSeat code value mods shell nested with
    | SourceSeat.Cycle -> gpuChangeSource state (SourceSeat.next state.InputSeat)
    | SourceSeat.Drop -> ()
    | SourceSeat.Nested ->
        if not (gpuPasteKey state code value mods) then gpuForwardKey state code value stamp mods
    | SourceSeat.Pass ->
        let used =
            if gpuCycleKey code value mods then gpuShortcut state code value mods || gpuPasteKey state code value mods
            else gpuPasteKey state code value mods || gpuShortcut state code value mods
        if not used then gpuForwardKey state code value stamp mods

// The same shortcuts on a physical output, for a window which it frames itself.
// Desktop Home, nested compositors, fullscreen and capturing windows get their
// keys untouched. With nothing focused only switching works, so that an empty
// workspace can be left again.
let private gpuPhysicalShortcut (state: GpuSurfaceState) code mods =
    let sid = WM.focused state.Desktop
    if not state.Prism.On || state.Parent.IsSome || not state.ApplicationDesktop ||
       (sid >= 0 && not (gpuPrismMoves state sid)) || gpuNestedDesktop state sid ||
       gpuRelativeCaptured state then false
    elif code = 15 && mods &&& 0x44 <> 0 then // Alt+Tab
        let next = WM.replacement state.Desktop sid (gpuEligible state)
        if next >= 0 then gpuWindowFocus state next
        true
    elif mods &&& 0x88 = 0 then false
    else
        let shift = mods &&& 0x22 <> 0
        match Server.shortcut state.Desktop code shift with
        | Server.Workspace (ws, move) ->
            gpuSwitch state ws move
            true
        | _ when sid < 0 -> false
        | _ when code = 57 && not shift ->
            // There is no launcher here: Super+Space keeps its usual meaning.
            gpuChangeSource state (SourceSeat.next state.InputSeat)
            true
        | _ -> gpuPrismShortcut state code shift

let private gpuWindowKey (state: GpuSurfaceState) (source: GpuInputSource) header usage value stamp =
    let sid = WM.focused state.Desktop
    // A focused nested desktop gets every Space chord as a plain key, and cycles its
    // own source. For any other window the seat cycles this desktop's source, except
    // that an opted-in output takes Super+Space and Super+Shift+Space itself.
    let shellSpace = state.ApplicationDesktop && state.Prism.On
    let reply =
        if gpuNestedDesktop state sid then SeatClient.nestedKey state.Desktop source.Index usage value
        else SeatClient.physicalKey state.Desktop source.Index usage value (sid >= 0) (not state.ApplicationDesktop) shellSpace
    // Repeats and the release follow their press, on this source only and
    // whatever is focused by now. A new press is always judged afresh.
    let tracked = usage >= 0 && usage < source.Taken.Length
    let taken = tracked && value <> 1 && source.Taken.[usage]
    if tracked && (value = 0 || value = 1) then source.Taken.[usage] <- false
    let code = inputEvdevKey usage
    let mods = SeatWire.modifiers reply
    let action = SeatWire.action reply
    let shortcut () =
        let used = tracked && value = 1 && gpuPhysicalShortcut state code mods
        if used then source.Taken.[usage] <- true
        used
    // The seat's own shortcuts work over the chooser. It sees every other key, even one
    // already taken or bound for the console, so that no release is lost or leaked.
    let cycles = gpuCycleKey code value mods
    let system =
        cycles || action = SeatWire.Unfocus || action = SeatWire.Fullscreen || action = SeatWire.CycleSource
    let chosen = not system && gpuPasteKey state code value mods
    match action with
    | _ when taken || chosen -> ()
    | SeatWire.Console -> inputSendAt state.ConsoleOutput header value (stamp * 1L<tsc>)
    | SeatWire.Unfocus -> gpuWindowFocus state -1
    | SeatWire.Fullscreen -> gpuWindowFullscreen state sid
    | SeatWire.CycleSource -> gpuChangeSource state (SourceSeat.next state.InputSeat)
    | SeatWire.Forward ->
        if not (shortcut ()) && not (cycles && gpuPasteKey state code value mods) then
            gpuForwardKey state code value stamp mods
    | _ -> if sid < 0 then shortcut () |> ignore

let private gpuDesktopInput (state: GpuSurfaceState) (source: GpuInputSource) header value stamp =
    let kind = inputKind header
    let code = inputCode header
    // SYN is deferred until the end of the drain; keys, buttons and axes
    // must instead see every preceding move (including its focus change).
    if kind = INPUT_CAP then
        // The lane is the authority here, never the device id in the header.
        state.Relative <- RelativePointer.announce source.Index code value state.Relative
        gpuCursorRefresh state ()
    // Contacts have positions of their own. They bypass the seat, its pointer and
    // any relative capture.
    elif kind = INPUT_TOUCH then
        let phase = inputTouchPhase code
        let slot = inputTouchSlot code
        if slot >= 0 && slot < TOUCH_MAX_CONTACTS then
            if phase = TouchSeat.Down && source.Pending then gpuPointerApply state source stamp
            gpuTouchInput state source.Index (inputDev header) slot phase
                (TouchSeat.pixel state.Width (inputTouchX value)) (TouchSeat.pixel state.Height (inputTouchY value)) stamp
    elif gpuRelativeInput state source kind code value stamp then ()
    elif kind = INPUT_REL && code = 0 then source.Pending <- SeatClient.motion state.Desktop source.Index SeatWire.RelativeX value
    elif kind = INPUT_REL && code = 1 then source.Pending <- SeatClient.motion state.Desktop source.Index SeatWire.RelativeY value
    elif kind = INPUT_ABS && code = ABS_X then source.Pending <- SeatClient.motion state.Desktop source.Index SeatWire.AbsoluteX value
    elif kind = INPUT_ABS && code = ABS_Y then source.Pending <- SeatClient.motion state.Desktop source.Index SeatWire.AbsoluteY value
    elif kind = INPUT_KEY then
        if source.Pending then gpuPointerApply state source stamp
        gpuWindowKey state source header code value stamp
        gpuCursorRefresh state ()
    elif kind = INPUT_BTN then
        gpuPointerApply state source stamp
        gpuPointerButton state source.Index code (if value = 0 then 0 else 1) stamp
    elif kind = INPUT_REL && (code = 6 || code = 8) then
        gpuPointerApply state source stamp
        // Native REL_WHEEL is opposite to the compositor convention.
        gpuScroll state (if code = 8 then -value else 0) (if code = 6 then value else 0) stamp

// Parent events already carry surface-local coordinates and evdev codes. The
// result says whether this was pointer motion, then whether a contact moved.
let private gpuParentEvent (state: GpuSurfaceState) (p: ParentSurface) (source: GpuInputSource) length (lastPtrStamp: int64) : struct (bool * bool * int64) =
    let data = kAdd state.Surfaces 2048<bytes>
    let mutable isPointer = false
    let mutable isTouchMove = false
    let mutable ptrStamp = lastPtrStamp
    if length < 12 || length > 64 || length &&& 3 <> 0 ||
       endpointReadRecord p.Events data (length * 1<bytes>) <> 1 then
        if source.Pending then gpuPointerApply state source ptrStamp
        p.Open <- false
    elif kRd32 data 8<bytes> = p.Sid then
        if gpuTypedMsg data length COMP_EV_CLOSE_SIZE COMP_EV_CLOSE_HDR then
            // A failure which already ended the surface is not a clean close.
            if p.Open then p.Closed <- true
            p.Open <- false
        elif gpuTypedMsg data length COMP_EV_CONFIGURE_SIZE COMP_EV_CONFIGURE_HDR then
            let q = kStruct<CompEvConfigure> data
            if q.Serial >= p.Serial then
                if q.Serial <> p.Serial then
                    // Content belongs to one configuration, even if its reply is still due.
                    p.SceneSubmitted <- 0L
                    p.SceneAccepted <- 0L
                p.Serial <- q.Serial
                parentMarkDirty p 0 0 state.Width state.Height
        elif gpuTypedMsg data length COMP_EV_FOCUS_SIZE COMP_EV_FOCUS_HDR then
            if source.Pending then gpuPointerApply state source ptrStamp
            let sid = WM.focused state.Desktop
            let q = kStruct<CompEvFocus> data
            p.Focused <- q.In = 1
            if not p.Focused then
                SeatClient.blur state.Desktop
                SourceSeat.blur state.InputSeat
                gpuPanelCancel state
                Option.iter (fun (layer: Shell.Layer) -> Shell.dismiss layer) state.Layer
                match state.Overlay with
                | Some ov when state.OverlayKeys ->
                    // Releases after this point never arrive here.
                    for code = 0 to state.KeysTaken.Length - 1 do state.KeysTaken.[code] <- false
                    if state.Prism.On && ov.Dismiss () then gpuComposeOverlay state ov
                | _ -> ()
                state.Buttons <- 0
                state.DragSid <- -1
                state.GrabSid <- -1
                gpuTouchCancelChromes state
            if sid >= 0 then
                gpuQueueFocus state sid p.Focused
                // The focus-out also ends what a contact pressed there.
                if not p.Focused then TouchSeat.blur state.Touch sid
        // The parent ends every contact which it began, with or without the focus.
        elif gpuTypedMsg data length COMP_EV_TOUCH_SIZE COMP_EV_TOUCH_HDR then
            let q = kStruct<CompEvTouch> data
            if TouchSeat.packedValid q.Contact then
                let phase = TouchSeat.packedPhase q.Contact
                if phase = TouchSeat.Down && source.Pending then gpuPointerApply state source ptrStamp
                isTouchMove <- phase = TouchSeat.Move
                gpuTouchInput state source.Index 0 (TouchSeat.packedId q.Contact) phase (q.X >>> 8) (q.Y >>> 8) q.Tsc
        elif p.Focused then
            if gpuTypedMsg data length COMP_EV_KEY_SIZE COMP_EV_KEY_HDR then
                if source.Pending then gpuPointerApply state source ptrStamp
                let q = kStruct<CompEvKey> data
                gpuParentKey state q.Code q.Value q.Tsc q.Mods
            elif gpuTypedMsg data length COMP_EV_POINTER_SIZE COMP_EV_POINTER_HDR then
                let q = kStruct<CompEvPointer> data
                source.Pending <- SeatClient.hostedMotion state.Desktop q.X q.Y
                ptrStamp <- q.Tsc
                isPointer <- true
            elif gpuTypedMsg data length COMP_EV_BUTTON_SIZE COMP_EV_BUTTON_HDR then
                let q = kStruct<CompEvButton> data
                if source.Pending then gpuPointerApply state source q.Tsc
                gpuPointerButton state source.Index (q.Code - 0x110) q.Value q.Tsc
            elif gpuTypedMsg data length COMP_EV_AXIS_SIZE COMP_EV_AXIS_HDR then
                let q = kStruct<CompEvAxis> data
                if source.Pending then gpuPointerApply state source q.Tsc
                gpuScroll state q.Wheel q.HWheel q.Tsc
    struct (isPointer, isTouchMove, ptrStamp)

let private gpuStartShell state (desktop: DesktopShell) (parent: ParentSurface) =
    state.Chrome <- Some (gpuMakeChrome state)
    let request () =
        match state.Layer with Some layer -> layer.Invalid <- true | None -> ()
        Server.request state.Desktop
    let focus sid =
        if sid >= 0 && sid < gpuSurfMax && gpuSurfGet state sid 0 = 1 && WM.isVisible state.Desktop sid then
            state.Hidden <- state.Hidden &&& ~~~(1 <<< sid)
    
            gpuWindowFocus state sid
            request ()
    state.Layer <- Shell.create desktop.Server state.Width state.Height desktop.Clock desktop.Stats (desktop.Current ())
                       (fun index -> desktop.Pending <- index) focus (fun ws -> gpuSwitch state ws false)
                       (fun () ->
                           if parent.Open then parent.Closed <- true
                           parent.Open <- false) request
                       (fun id -> if parent.Open && parent.Focused then gpuOverlayAction state (OverlaySelectSource id))
                       (SourceSeat.current state.InputSeat) desktop.UiFaces
    if state.Layer.IsNone then
        putS "[HOME] shell initialization failed\n"
        parent.Closed <- false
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
                ov.SetWorkspace (WM.workspace state.Desktop)
                ov.UpdateWindows (tabs.ToArray())
            let recording = match capture with Some (c: GpuCapture) -> c.Active | None -> false
            if ov.Tick recording (SourceSeat.current state.InputSeat) then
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
        if Shell.tick layer (SourceSeat.current state.InputSeat) then
            layer.Invalid <- true
            Server.request state.Desktop

let private gpuAbortDisplay display ports =
    gpuCloseServerPorts ports
    match display with
    | Scanout (_, capture, _, _, _, _, scene) ->
        Option.iter captureClosePorts capture
        Option.iter Render.close scene
    | Hosted p -> Option.iter Render.close p.RenderLane // The caller still owns the parent connection.

// A drain consumes only the source selected by sourcesWait. Preserve the
// input record barriers while coalescing motion into one pointer application.
let private gpuDrainInput (state: GpuSurfaceState) (source: GpuInputSource) event msg budget =
    let mutable current = msg
    let mutable remaining = budget
    let mutable ended = false
    let mutable deferred = false
    let mutable stamp = 0L
    while current <> NOT_READY do
        let mutable motion = false
        match state.Parent with
        | Some p ->
            let struct (pointer, touchMove, nextStamp) = gpuParentEvent state p source current stamp
            if pointer then
                deferred <- true
                stamp <- nextStamp
            if pointer || touchMove then motion <- p.Open
        | None when current = ENDPOINT_CLOSED -> ended <- true
        | None ->
            let struct (status, value, t) = (Option.get source.Device).Read()
            if status = 1 then
                let kind = inputKind current
                motion <- kind = INPUT_REL || kind = INPUT_ABS || kind = INPUT_SYN
                if motion then stamp <- t
                if kind = INPUT_SYN then deferred <- true
                gpuDesktopInput state source current value t
                if kind = INPUT_TOUCH && inputTouchPhase (inputCode current) = TouchSeat.Move then motion <- true
        // Route the next event by the new geometry.
        if state.LookChanged then gpuAdoptLook state
        if motion && remaining > 0 then
            remaining <- remaining - 1
            current <- trySync event
        else current <- NOT_READY
    if deferred || source.Pending then gpuPointerApply state source stamp
    ended

let private gpuPanelAnimating (state: GpuSurfaceState) =
    (state.Layer.IsSome || state.Overlay.IsSome) &&
    (state.Look.Motion || Theme.isShowcase state.Look.Panel) &&
    (match state.Layer, state.Overlay with
     | Some layer, _ -> Shell.isAnimating layer
     | None, Some ov -> ov.IsAnimating ()
     | None, None -> false)

let private gpuWaitLoop (state: GpuSurfaceState) input ready consoleReady (capture: GpuCapture option) =
    let now = nowUs ()
    // Ask before planning: the managed shell's reply can request a repaint,
    // which the plan must see. Every wake ticks the panel, so other traffic
    // may postpone this deadline but never the animation.
    let animation = if gpuPanelAnimating state then deadlineAtUs (now + 16000L<us>) else deadlineNever
    let facts =
        match state.Parent with
        | Some p ->
            (if gpuRegionCount p.Dirty > 0 then Loop.Dirty else 0) |||
            (match p.Blocked with Never -> 0 | _ -> Loop.Blocked)
        | None -> if gpuPresentFullscreen || state.ConSid < 0 then 0 else Loop.Console
    let plan = WM.invoke state.Desktop (CompositWire.request Loop.Wait (int now) facts)
    let interests = int (plan >>> 32)
    let delay = int plan
    let due = if delay < 0 then deadlineNever else deadlineAtUs (now + int64 delay * 1L<us>)
    // Without damage there is nothing to retry, and a passed deadline would spin.
    let due = if state.Parent.IsNone && gpuDirtyAny = 1 then deadlineEarliest due state.ImageRetry else due
    let due = deadlineEarliest animation due
    // Motion owns no other wake. Each step rearms this until all are at rest.
    // Until the parent is ready its reply or the plan's delay wakes the loop;
    // a passed motion deadline would spin.
    let due = if state.Prism.Moving <> 0 && gpuPrismReady state now then deadlineEarliest due state.Prism.NextFrame else due
    // Requests, approvals and clipboard contents expire without any event, even with the
    // chooser closed. The work step of each wake looks. An empty clipboard needs no wake.
    let due =
        if PasteDesktop.hasExpiry state.Paste then deadlineEarliest due (deadlineAtUs (now + 250000L<us>))
        else due
    // A held CONFIGURE is due even while the parent blocks motion. The work step
    // of that wake ends the hold, so a passed deadline cannot spin.
    let mutable due = due
    let mutable held = state.Prism.ConfigHeld
    while held <> 0 do
        due <- deadlineEarliest due state.Prism.ConfigDue.[gpuFirstSlot held]
        held <- held &&& (held - 1)
    let struct (control, fences) = gpuControlWait state input interests
    let extra =
        match state.Parent with
        | Some p when interests &&& Loop.ParentWait <> 0 ->
            Choose(gpuRecv input Loop.ParentSource p.Blocked, control)
        | None when interests &&& Loop.ConsoleWait <> 0 ->
            match control with Never -> consoleReady | _ -> Choose(control, consoleReady)
        | _ -> control
    let hardware =
        if state.Parent.IsNone && interests &&& Loop.DisplayWait <> 0 then
            let captureDue = match capture with Some c when c.Active -> c.Due | _ -> deadlineNever
            gpuPresentDeadline captureDue
        else deadlineNever
    let msg = sourcesWait ready extra (deadlineEarliest fences (deadlineEarliest hardware due))
    if msg = NOT_READY then input.Source <- Loop.Timer
    struct (msg, state.FenceMask <> 0 && deadlinePassed fences)

// The parent answered the frame in flight. Launches it showed start their
// clock now; after a rejection they stay held for the next submission.
let private gpuPrismReplied (state: GpuSurfaceState) accepted =
    let p = state.Prism
    let shown = if accepted then p.LaunchSent &&& p.LaunchHeld else 0
    p.LaunchSent <- 0
    if shown <> 0 then
        let now = nowUs ()
        for sid = 0 to gpuSurfMax - 1 do
            if shown &&& (1 <<< sid) <> 0 then p.Motions.[sid].Time <- int64 (usToMsFloor now)
        p.LaunchHeld <- p.LaunchHeld &&& ~~~shown
        p.Moving <- p.Moving ||| shown
        p.NextFrame <- deadlineEarliest p.NextFrame (deadlineAtUs (now + 16000L<us>))

let private gpuParentReply (state: GpuSurfaceState) (p: ParentSurface) (started: int64<us>) msg =
    let event =
        if msg = 3 then FrameWire.Accepted
        elif msg = ENDPOINT_CLOSED then FrameWire.Closed
        else FrameWire.Rejected
    let reply = FrameClient.notify state.Desktop (int64 started) event
    // A flat frame has submitted no content. After a refusal, send it all again.
    p.SceneAccepted <- (if event = FrameWire.Accepted then p.SceneSubmitted else 0L)
    p.SceneSubmitted <- 0L
    gpuPrismReplied state (event = FrameWire.Accepted)
    PasteDesktop.replied state.Paste (event = FrameWire.Accepted)
    state.MaxPresentUs <- max state.MaxPresentUs (FrameClient.latency reply)
    match int reply with
    | FrameWire.Redamage -> parentMarkDirty p 0 0 state.Width state.Height
    | FrameWire.Retire ->
        putS "[NEST] repeated frame rejection; retiring surface\n"
        p.Open <- false
    | FrameWire.Disconnect -> p.Open <- false
    | _ -> ()

let private gpuLifecycle state (capture: GpuCapture option) captureEvent =
    let mutable facts = if state.PendingAttach.IsSome then Loop.AttachPending else 0
    match state.Shell with
    | Some desktop when desktop.Pending >= 0 -> facts <- facts ||| Loop.LaunchPending
    | _ -> ()
    match capture with
    | Some c when not c.Attached ->
        match captureEvent with Never -> () | _ -> facts <- facts ||| Loop.Detached
    | Some c when c.Active -> facts <- facts ||| Loop.Capturing
    | _ -> ()
    facts

let private gpuLaunch state (desktop: DesktopShell) =
    let index = desktop.Pending
    desktop.Pending <- -1
    let launched = gpuWithoutDesktop (fun () -> desktop.Launch index)
    match state.Layer with
    | Some layer ->
        Shell.setCatalog layer (desktop.Current ())
        if desktop.Reopen () then Shell.launcher layer
        layer.Invalid <- true
    | None -> ()
    Server.request state.Desktop
    launched

let private gpuLoopCheckpoint state started =
    state.MaxWorkUs <- max state.MaxWorkUs (int64 (nowUs () - started))
    if deadlinePassed state.NextReport then
        if max state.MaxInputUs (max state.MaxWorkUs state.MaxPresentUs) >= 33000L then
            let sched = rtProcSchedSnapshot (selfPid ())
            logEvent 3 301
            putS (if state.Parent.IsSome then "[NEST]" else "[GPU-P]")
            putS " slow us input="; putd (int state.MaxInputUs)
            putS " loop="; putd (int state.MaxWorkUs)
            putS " present="; putd (int state.MaxPresentUs)
            putS " worker="; putd (int state.MaxWorkerUs)
            putS " paint="; putd (int state.MaxPaintUs)
            putS " submit="; putd (int state.MaxSubmitUs)
            putS " app-uploads="; putd state.SceneUploads
            putS " app-reuses="; putd state.SceneReuses
            putS " max-ready="; putd (int (int64 sched.MaxReadyTicks / int64 (max 1 tscPerUs))); nl ()
        state.MaxInputUs <- 0L
        state.MaxWorkUs <- 0L
        state.MaxPresentUs <- 0L
        state.MaxWorkerUs <- 0L
        state.MaxPaintUs <- 0L
        state.MaxSubmitUs <- 0L
        state.SceneUploads <- 0
        state.SceneReuses <- 0
        state.NextReport <- deadlineInMs 1000L<ms>
        // A killed child's frame can outlive the reaping of its lane.
        FrameLayers.sweep ()
    // A perpetually ready input queue never enters syncUntil.
    procCheckpoint () |> ignore

let mutable gpuScanoutOverlayFactory : (struct (int * int * DesktopHost.UiFonts option) -> HostedOverlay option) =
    fun _ -> None

// The same compositor loop serves a physical output or a parent's surface.
let private gpuRunBound display (ports: GpuServerPort[]) applicationDesktop width height shell uiFonts themeName (overlay: HostedOverlay option) desktop =
    PrismSurface.setOffHeapArtProvider DesktopArt.wallpaperOffHeap
    PrismSurface.setArtProvider DesktopArt.wallpaper
    putS "[GPU-P] started\n"
    bufCapStrict ()
    let look = gpuApplyTheme themeName
    putS "[GPU-P] theme="
    putS look.Base.Name
    nl ()
    let overlay =
        match overlay, display with
        | None, Scanout _ -> gpuScanoutOverlayFactory (struct (width, height, uiFonts))
        | _ -> overlay
    let surfaces = pageAllocK ()
    if not (kIsNull surfaces) then
        kZero surfaces pageBytes
        let renders : RenderSource option =
            match overlay with
            | Some ov ->
                match ov.MachineRenders with
                | Some factory -> Some { Factory = factory; LastKey = 0 }
                | None -> None
            | None -> None
        // Requests are refused until the desktop exists.
        let paste : PasteSeat =
            { Chooser = PasteDesktop.create (fun () -> int64 (nowUs ()) / 1000L); Allows = (fun _ -> false) }
        let clients = Array.map (fun port -> gpuServerClient paste renders port) ports
        let struct (drawing, capturePorts, inputs, console, renderer, audio, parent, physical, scene) =
            match display with
            | Scanout (device, capture, seat, keys, gt, sound, lane) ->
                let target = Drawing.scanout desktop gt applicationDesktop (gpuDamageStorage surfaces)
                struct (target, capture, seat, keys, gt, Some sound, None, Some device, lane)
            | Hosted p ->
                struct (Drawing.surface p.Pixels width, None, [p.Events], 0L<sendendpoint>, None, None, Some p, None, p.RenderLane)
        let state0 = gpuSurfaceState surfaces clients paste.Chooser console drawing applicationDesktop parent width height shell uiFonts desktop
        let overlayKeys = overlay.IsSome && shell.IsNone && parent.IsSome
        let state = { state0 with Overlay = overlay; OverlayKeys = overlayKeys; Display = physical; SceneLane = scene }
        paste.Allows <- gpuPasteAllows state
        let notify = Theme.onChanged
        Theme.onChanged <- (fun theme ->
            notify theme
            state.LookChanged <- true)
        let struct (pointerX, pointerY) = SeatClient.configure state.Desktop width height
        state.PointerX <- pointerX
        state.PointerY <- pointerY
        gpuWallpaper state |> ignore
        let struct (logW, logH, dispScale) = gpuLogicalSize width height
        let struct (wallOffBytes, auxOffBytes) = PrismSurface.offHeapStats ()
        putS (if parent.IsSome then "[NEST]" else "[GPU-P]")
        putS " mode="; putd width; putc 120; putd height
        putS " logical="; putd logW; putc 120; putd logH; putS "@"; putd dispScale; putS "x"
        putS " heap-used="; putd (int (int64 (gcUsedBytes ()) / 1024L)); putS "KiB"
        putS " heap-semi="; putd (int (int64 (gcSemispaceBytes ()) / 1024L)); putS "KiB"
        putS " offheap-wall="; putd (int (wallOffBytes / 1024L)); putS "KiB"
        putS " offheap-blur="; putd (int (auxOffBytes / 1024L)); putS "KiB\n"
        match shell, parent, overlay with
        | Some desktop, Some output, _ -> gpuStartShell state desktop output
        | None, _, Some ov ->
            let initial = ov.OnBoot ()
            for slot = 0 to initial.Length - 1 do
                match initial.[slot] with
                | Some bootPort when slot < clients.Length && clients.[slot].Retired ->
                    clients.[slot] <- gpuServerClient paste renders bootPort
                | Some bootPort -> gpuCloseServerPort bootPort
                | None -> ()
        | _ -> ()
        state.TopInset <- gpuTopInset state
        if state.Prism.On && state.Prism.Reduced then
            Option.iter (fun (layer: Shell.Layer) -> Shell.setReducedMotion layer true) state.Layer
            Option.iter (fun (ov: HostedOverlay) -> ov.SetReducedMotion true) state.Overlay
        if applicationDesktop then gpuSurfFlushDirty state
        else
            Server.beginFrame state.Desktop
            gpuConAdopt state ()
            Server.finishFrame state.Desktop
        let input = { Source = 0 }
        let capture = Option.map gpuCaptureCreate capturePorts
        let sources = Array.zeroCreate (List.length inputs)
        SeatClient.initialize state.Desktop sources.Length
        if parent.IsNone then state.Relative <- RelativePointer.create sources.Length
        List.iteri (fun i rx ->
            let seat = if parent.IsSome then None else Some (DeviceSeat(rx) :> GraphicsCaps.ISeat)
            sources.[i] <- { Rx = rx; Device = seat; Index = i; Pending = false; Held = 0; Taken = Array.create 256 false }) inputs
        let clientCount = clients.Length
        let captureIndex = clientCount + sources.Length
        let displayIndex = captureIndex + 1
        let replyIndex = displayIndex + 1
        let audioIndex = replyIndex + 1
        let overlayIndex = audioIndex + 1
        let wakes =
            match overlay, shell with
            | Some ov, _ -> ov.Wakes
            | None, Some desktop ->
                match desktop.Wayland with
                | Some (ev, attach) -> [| ev, (fun _ -> gpuWithoutDesktop attach) |]
                | None -> [||]
            | _ -> [||]
        // Launcher services follow the fixed set, then the render and clipboard channels
        // of the current clients. Only these are ever renumbered.
        let serviceIndex = overlayIndex + wakes.Length
        let own = match shell with Some app -> app.AddServices | None -> None
        // Without these, only a client with a clipboard changes the services.
        let managed = own.IsSome || renders.IsSome
        let addServices (services: ResizeArray<Event>) =
            match own with
            | Some add -> add services
            | None -> ()
            for client in clients do
                gpuRenderEvents client services
                gpuPasteEvents client services
        let mutable servicesChanged = managed
        for client in clients do
            if client.Paste.IsSome then servicesChanged <- true
        let serviceSlots = if servicesChanged then gpuServiceSlots else 0
        let mutable events =
            Array.init (serviceIndex + serviceSlots) (fun i ->
                if i >= serviceIndex then Never
                elif i < clientCount then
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
                    if parent.IsNone then gpuRecv input i (gpuPresentEvent renderer) else Never
                else
                    match capture with
                    | Some c -> gpuRecv input i (endpointRecvEvent c.Ports.CaptureCommand)
                    | None -> Never)
        let mutable ready = sourcesCreate events
        match shell with
        | Some app when state.Layer.IsSome -> app.Ready ()
        | _ -> ()
        let consoleReady = gpuRecv input Loop.ConsoleSource ConsoleOutput
        let binding =
            sources.Length ||| (if parent.IsSome then Loop.Hosted else 0) |||
            (if shell.IsSome || overlay.IsSome then Loop.Clock else 0) |||
            (if shell.IsSome && state.Layer.IsNone then Loop.Failed else 0)
        let mutable actions = WM.invoke desktop (CompositWire.request Loop.Bind clientCount binding)
        let mutable msg = NOT_READY
        let mutable started = 0L<us>
        let mutable ended = false
        // Each continuation replaces the exhausted tape. No action can
        // substitute a source for the one that actually woke this binding.
        while actions <> int64 Loop.Stop do
            let action = int actions &&& 255
            actions <- (actions >>> 8) &&& 0x00FFFFFFFFFFFFFFL
            let i = input.Source
            if state.LookChanged then gpuAdoptLook state
            match action with
            | Loop.PlanWait ->
                // The last wake is fully handled, so no index is in use here.
                if servicesChanged then
                    servicesChanged <- false
                    let services = ResizeArray<Event>()
                    addServices services
                    // Withdraw the old subscriptions before replacing them.
                    sourcesClose ready
                    let missing = serviceIndex + services.Count - events.Length
                    if missing > 0 then
                        events <- Array.append events (Array.create (missing + gpuServiceSlots) Never)
                        gpuSetServices input events serviceIndex services
                        ready <- sourcesCreate events
                    else
                        // The same set keeps its turn order, so that frequent
                        // service changes cannot starve the other sources.
                        gpuSetServices input events serviceIndex services
                        sourcesRefresh ready
                let struct (word, due) = gpuWaitLoop state input ready consoleReady capture
                started <- nowUs ()
                msg <- word
                ended <- false
                actions <- WM.invoke desktop (Loop.wake input.Source word (word = ENDPOINT_CLOSED) due)
            | Loop.PlanWork ->
                gpuPrismWork state
                if gpuPasteWork state then servicesChanged <- true
                let mutable facts =
                    match parent with
                    | Some p when not p.Open -> Loop.Closing
                    | Some p -> if gpuRegionCount p.Dirty > 0 then Loop.Dirty else 0
                    | None -> if gpuDirtyAny = 1 then Loop.Dirty else 0
                if ended then facts <- facts ||| Loop.InputEnded
                if gpuLifecycle state capture events.[captureIndex] <> 0 then facts <- facts ||| Loop.Lifecycle
                actions <- WM.invoke desktop (CompositWire.request Loop.Work (int (nowUs ())) facts)
            | Loop.PlanFinish ->
                let facts = gpuLifecycle state capture events.[captureIndex]
                let mutable vacant = 0
                if facts &&& (Loop.LaunchPending ||| Loop.AttachPending) <> 0 then
                    for slot = 0 to min clientCount gpuSurfMax - 1 do
                        if clients.[slot].Retired then vacant <- vacant ||| (1 <<< slot)
                actions <- WM.invoke desktop (CompositWire.request Loop.Finish vacant facts)
            | Loop.ServiceDisplay when parent.IsNone ->
                gpuPresentService renderer (i = displayIndex)
                gpuSliceT0 <- int64 (cycles ())
            | Loop.Hotplug when parent.IsNone ->
                gpuHotplugService audio
                gpuDisplayResizeMaybe state
            | Loop.Promote when state.FenceMask <> 0 ->
                let retained = state.Prism.Retained
                gpuSurfPromote state
                if state.Prism.Retained <> retained then gpuCursorRefresh state ()
            | Loop.ParentWritable when i = Loop.ParentSource && parent.IsSome ->
                let p = Option.get parent
                p.Blocked <- Never
                let event = if msg = ENDPOINT_CLOSED then FrameWire.Closed else FrameWire.Writable
                if int (FrameClient.notify desktop (int64 started) event) = FrameWire.Disconnect then p.Open <- false
            | Loop.ResetControl | Loop.RetryControl when i <= Loop.ControlBase && i > Loop.ParentSource ->
                let sid = Loop.ControlBase - i
                if action = Loop.ResetControl then
                    DeliveryClient.reset desktop sid
                    gpuSurfSet state sid gpuSurfDelivery 0
                    // Nobody reads this lane any more.
                    TouchSeat.drop state.Touch sid
                    for client in clients do
                        match client.Paste with
                        | Some s when s.Access.Slot = sid -> gpuPasteLeave state.Paste s
                        | _ -> ()
                else
                    gpuEventControl state sid
                    gpuTouchRetry state sid
            | Loop.Serve when i >= 0 && i < clientCount && not clients.[i].Retired ->
                let retained = state.Prism.Retained
                gpuServe state (i + 1) msg
                // A new frame may have grown its window under a resting pointer.
                if state.Prism.Retained <> retained then gpuCursorRefresh state ()
            | Loop.Reap when i >= 0 && i < clientCount && not clients.[i].Retired ->
                let client = clients.[i]
                gpuReap state i (msg = ENDPOINT_CLOSED)
                events.[i] <- Never
                if client.Paste.IsSome || (managed && (client.Render.IsSome || client.Port.RenderApp.IsSome)) then
                    servicesChanged <- true
            | Loop.Drain when i >= clientCount && i < captureIndex ->
                let budget = int actions &&& 255
                actions <- actions >>> 8
                ended <- gpuDrainInput state sources.[i - clientCount] events.[i] msg budget
                if ended && parent.IsNone then
                    state.Relative <- RelativePointer.sourceClosed sources.[i - clientCount].Index state.Relative
                    gpuTouchCancelLane state sources.[i - clientCount].Index
                    gpuCursorRefresh state ()
            | Loop.Callback when i >= overlayIndex && i < events.Length && msg <> ENDPOINT_CLOSED ->
                if i < serviceIndex then
                    let handle = snd wakes.[i - overlayIndex]
                    state.PendingAttach <- handle msg
                // The service already ran inside its own event.
                elif msg = 1 then servicesChanged <- true
            | Loop.Audio when i = audioIndex && audio.IsSome -> mdAudioService (Option.get audio) msg
            | Loop.ReplaceDisplay when i = displayIndex && parent.IsNone ->
                events.[i] <- gpuRecv input i (gpuPresentEvent None)
            | Loop.ParentReply when i = replyIndex && parent.IsSome ->
                gpuParentReply state (Option.get parent) started msg
            | Loop.CaptureRequest when i = captureIndex && capture.IsSome ->
                gpuCaptureRequest (Option.get capture) gpuFbWidth gpuFbHeight msg
            | Loop.Retire when i >= clientCount && i < events.Length && (ended || msg = ENDPOINT_CLOSED) ->
                events.[i] <- Never
                // A lane which closes while idle is retired without a drain.
                if i < captureIndex && parent.IsNone then
                    state.Relative <- RelativePointer.sourceClosed sources.[i - clientCount].Index state.Relative
                    gpuTouchCancelLane state sources.[i - clientCount].Index
                    gpuCursorRefresh state ()
            | Loop.Tick -> gpuTickShell state capture
            | Loop.DrainConsole when parent.IsNone -> gpuConDrain state ()
            | Loop.Flush -> gpuSurfFlushDirty state
            | Loop.Capture when capture.IsSome && (Option.get capture).Attached ->
                Drawing.capture state.Drawing (Option.get capture) (gpuPaintBox state)
            | Loop.RetireCapture when capture.IsSome && not (Option.get capture).Attached ->
                events.[captureIndex] <- Never
            | Loop.SkipLaunch when shell.IsSome -> (Option.get shell).Pending <- -1
            | Loop.RejectAttach when state.PendingAttach.IsSome ->
                gpuCloseServerPort (Option.get state.PendingAttach)
                state.PendingAttach <- None
            | code when code >= Loop.LaunchBase && code < Loop.AttachBase + gpuSurfMax ->
                let launch = code < Loop.AttachBase
                let slot = code - (if launch then Loop.LaunchBase else Loop.AttachBase)
                if slot >= clientCount || not clients.[slot].Retired then failwith "occupied compositor slot"
                let port =
                    match launch, shell, state.PendingAttach with
                    | true, Some app, _ when app.Pending >= 0 ->
                        // Even a failed launch may have changed the services.
                        if managed then servicesChanged <- true
                        gpuLaunch state app
                    | false, _, Some incoming ->
                        state.PendingAttach <- None
                        Some incoming
                    | _ -> failwith "missing compositor client grant"
                match port with
                | Some p ->
                    clients.[slot] <- gpuServerClient paste renders p
                    if clients.[slot].Render.IsSome || clients.[slot].Paste.IsSome then servicesChanged <- true
                    events.[slot] <- gpuRecv input slot (endpointRecvEvent p.Request)
                | None -> ()
            // A pending service rebuild registers every source anyway.
            | Loop.Refresh -> if not servicesChanged then sourcesRefresh ready
            | Loop.Checkpoint -> gpuLoopCheckpoint state started
            | Loop.Timeout when parent.IsSome ->
                putS "[NEST] parent stopped acknowledging frames\n"
                (Option.get parent).Open <- false
            | _ -> failwith "invalid compositor action"
        Theme.onChanged <- notify
        sourcesClose ready
        PasteDesktop.shutdown paste.Chooser
        Option.iter gpuCloseServerPort state.PendingAttach
        for i = 0 to clients.Length - 1 do
            if not clients.[i].Retired then gpuReap state i false
        Option.iter Render.close state.SceneLane
        Option.iter (fun (layer: Shell.Layer) -> Shell.disposeDesktop layer) state.Layer
        Drawing.close state.Drawing
        pageFreeK surfaces
    else gpuAbortDisplay display ports

let private gpuRun display ports applications width height (shell: DesktopShell option) uiFonts themeName overlay =
    match shell with
    | Some app ->
        // The launcher retains ownership of the entire packaged desktop.
        gpuRunBound display ports applications width height shell uiFonts themeName overlay app.Server
    | None ->
        match WM.openDesktop () with
        | Some desktop ->
            gpuRunBound display ports applications width height None uiFonts themeName overlay desktop
            WM.close desktop
        | None ->
            putS "[GPU-P] compositor unavailable\n"
            gpuAbortDisplay display ports

let gpuProcWithOverlay capture ports inputs console renderer audio applicationDesktop uiFonts themeName (scene: Render.Port option) (overlay: HostedOverlay option) =
    let display = Scanout (physicalDisplay (), capture, inputs, console, renderer, audio, scene)
    gpuRun display ports applicationDesktop gpuFbWidth gpuFbHeight None uiFonts themeName overlay

let gpuProc capture ports inputs console renderer audio applicationDesktop uiFonts themeName (scene: Render.Port option) =
    gpuProcWithOverlay capture ports inputs console renderer audio applicationDesktop uiFonts themeName scene None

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

let private gpuParentPresent (client: GpuClient) sid buf serial boxes (scene: SceneFrame option) =
    gpuRegionLimit boxes 5
    let count = gpuRegionCount boxes
    let box i =
        if i >= count then 0L
        else
            let struct (x0, y0, x1, y1) = gpuRegionBox boxes i
            int64 x0 ||| (int64 y0 <<< 16) ||| (int64 x1 <<< 32) ||| (int64 y1 <<< 48)
    let regions: Graphics.Regions =
        { Sid = sid; Serial = serial; A = box 0; B = box 1; C = box 2; D = box 3; E = box 4; Image = WireIpc.share buf }
    let request =
        match scene with
        | None -> Graphics.PresentRegions regions
        | Some frame ->
            match frame.Content with
            | SceneHeld -> Graphics.PlaceRegions regions
            | _ -> Graphics.ReplaceRegions regions
    let payload = kAdd boxes (4 * gpuRegionBytes)
    let size = WireIpc.writeFrame payload (Graphics.RequestCodec.encode request)
    trySubmitImage client payload size buf

let private gpuParentCreate client w h decorated =
    let flags = COMP_F_OPAQUE ||| COMP_F_HIDE_POINTER ||| COMP_F_NESTED_SEAT ||| (if decorated then COMP_F_DECORATED else 0)
    createWindow client w h flags 0 0 false

// Append the scene to an exclusively owned frame whose base is up to date. The
// tail was cleared when it was allocated, and the length ends with the scene, so the
// receiver reads no other memory. Only new pixels follow the header.
let private gpuWriteScene buf size w h (source: SceneFrame) slices =
    let count = Slices.count slices
    let items = Slices.items slices
    let put i value = bufWr32 buf (size + i * 4) value
    bufFill buf size gpuSceneHeader 0
    put 0 gpuSceneMagic
    put 1 gpuSceneVersion
    put 2 source.SceneBytes
    put 3 (w ||| (h <<< 16))
    put 4 (source.SceneW ||| (source.SceneH <<< 16))
    put 5 count
    match source.Content with
    | ScenePixels (app, stride) ->
        let row = source.SceneW * 4
        let pixels = size + gpuSceneHeader
        if stride = row then bufCopy buf pixels app 0 (row * source.SceneH) |> ignore
        else
            for y = 0 to source.SceneH - 1 do
                bufCopy buf (pixels + y * row) app (y * stride) row |> ignore
    | SceneLease key -> put 6 key
    | SceneHeld -> ()
    for i = 0 to count - 1 do
        let p = i * Slices.Fields
        for pair = 0 to 2 do
            put (gpuSceneRects + i * 3 + pair) (items.[p + 1 + pair * 2] ||| (items.[p + 2 + pair * 2] <<< 16))
    bufSetLen buf source.SceneBytes

// True only if a configured surface was closed by its parent or its user. A
// layered output sends the pixels of one window beside the desktop, for the
// parent to compose. `scene` instead composes the layered frames of this output's
// own clients. gpuRun closes it, or this function if it never gets that far.
let private gpuHostedProc (outer: GpuPort) (ports: GpuServerPort[]) w h decorated shell uiFonts themeName overlay layered (scene: Render.Port option) =
    bufCapStrict ()
    // Per-desktop backing and protected lanes only. Borrowed client frames
    // remain charged to their allocators, not the rest of the desktop tree.
    ipcLimitCurrent 24576 128 128
    let client = gpuOpen outer
    let sid =
        if w < CompositWire.MinContent || h < CompositWire.MinContent || w > CompositWire.MaxContentWidth || h > CompositWire.MaxContentHeight ||
           not (gpuClientAvailable client) || int64 (windowEvents outer) = 0L then -1
        else gpuParentCreate client w h decorated
    let mutable serial = -1
    let mutable focused = false
    let mutable closed = false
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
            elif gpuTypedMsg data n COMP_EV_FOCUS_SIZE COMP_EV_FOCUS_HDR && kRd32 data 8<bytes> = sid then
                focused <- (kStruct<CompEvFocus> data).In = 1
            elif gpuTypedMsg data n COMP_EV_CLOSE_SIZE COMP_EV_CLOSE_HDR then waiting <- false
            msgRelease msg
    if serial < 0 then
        gpuCloseServerPorts ports
        Option.iter Render.close scene
    else
        let size = w * h * 4
        let scratch = bufAllocFrameTry size
        let pixels = if scratch <> 0 && bufIsContig scratch = 1 then bufAddrPtr scratch else kptrNull
        // The memory may be recycled. A repair paints the whole base before the
        // parent sees it; clear everything behind it here.
        let frame bytes =
            let buf = bufAllocFrameTry bytes
            if buf <> 0 then bufFill buf size (bufCap buf - size) 0
            buf
        // Both spares start with room for the base only.
        let spares = [| 0; 0 |]
        if not (kIsNull pixels) then
            spares.[0] <- frame size
            if spares.[0] <> 0 then spares.[1] <- frame size
        if spares.[1] <> 0 then
            let isFree spare = bufRefs spares.[spare] = 1
            // Replace at most one spare, and never one the parent still holds. If
            // that fails, both stay as they are.
            let ensureScene dirty need =
                if need <= 0 then false
                else
                    let spare = renderGrowSpare need (isFree 0) (bufCap spares.[0]) (isFree 1) (bufCap spares.[1])
                    if spare < 0 then true
                    else
                        let larger = frame need
                        if larger = 0 then false
                        else
                            let old = spares.[spare]
                            spares.[spare] <- larger
                            // It has no base yet. That is this spare's backlog,
                            // not damage for the parent.
                            gpuRegionAdd (kAdd dirty ((spare + 1) * gpuRegionBytes)) 0 0 w h
                            FrameLayers.cancel old
                            bufRelease old
                            true
            let presentFn s dirty slices (scene: SceneFrame option) =
                let generation = bufGeneration ()
                let need = match scene with Some source -> source.SceneBytes | None -> size
                let spare = renderPickSpare need (isFree 0) (bufCap spares.[0]) (isFree 1) (bufCap spares.[1])
                if spare < 0 then
                    // A small spare released since ensureScene needs no further
                    // change to wait for: come back at once and enlarge it.
                    if isFree 0 || isFree 1 then Some (Always 1) else Some (BuffersChanged generation)
                else
                    let buf = spares.[spare]
                    // Never send spare initialization/repair as visible damage.
                    let repair = gpuParentRepair dirty (spare = 0)
                    for i = 0 to gpuRegionCount repair - 1 do
                        let struct (x0, y0, x1, y1) = gpuRegionBox repair i
                        copyParentBox buf pixels w x0 y0 x1 y1
                    gpuRegionClear repair
                    // No one else holds this frame, so any record left on it
                    // was never read. Attach the new one before the parent can
                    // see the frame. If that fails, placeholders remain.
                    FrameLayers.cancel buf
                    match scene with
                    | Some source ->
                        // These slices name a local window, not GPU images.
                        gpuWriteScene buf size w h source slices
                    | None ->
                        bufSetLen buf size
                        if not (FrameLayers.publish buf (windowPeer client) slices) then
                            putS "[NEST] GPU slices dropped\n"
                    let blocked = gpuParentPresent client sid buf s dirty scene
                    if blocked.IsSome then FrameLayers.cancel buf
                    blocked
            let p =
                { Pixels = pixels; Layered = layered && renderSceneBytes w h 1 1 > 0; EnsureScene = ensureScene
                  RenderLane = scene; SceneSid = -1; SceneRetry = deadlineInMs 0L<ms>
                  SceneShows = 0L; SceneSubmitted = 0L; SceneAccepted = 0L
                  Events = windowEvents outer; Sid = sid; Serial = serial; Open = true; Closed = false
                  Dirty = kptrNull; Focused = focused
                  Reply = windowReplies outer
                  Blocked = Never; Present = presentFn }
            putS "[NEST] parent surface configured\n"
            gpuRun (Hosted p) ports true w h shell uiFonts themeName overlay
            closed <- p.Closed
        else
            gpuCloseServerPorts ports
            Option.iter Render.close scene
        // The parent still owns the slices of a frame in flight. If its lane
        // closes instead, it recovers them when reaping this client.
        for frame in spares do
            if frame <> 0 then
                if bufRefs frame = 1 then FrameLayers.cancel frame
                bufRelease frame
        if scratch <> 0 then bufRelease scratch
    // Every way out comes here, after the sessions which used it have closed.
    match overlay with
    | Some (ov: HostedOverlay) -> Option.iter Render.closeFactory ov.MachineRenders
    | None -> ()
    gpuClose client
    putS "[NEST] stopped\n"
    closed

let gpuNestedProc outer ports w h themeName = gpuHostedProc outer ports w h true None None themeName None false None |> ignore

let gpuDesktopProc outer w h uiFonts themeName shell =
    gpuHostedProc outer (Array.create gpuSurfMax gpuEmptyServerPort) w h true (Some shell) uiFonts themeName None false None

// The same desktop, but the physical output composes its application window.
// `uiFonts` draw the window frames; None means the embedded Noto.
let gpuLayeredDesktopProc outer w h uiFonts themeName shell =
    gpuHostedProc outer (Array.create gpuSurfMax gpuEmptyServerPort) w h true (Some shell) uiFonts themeName None true None

// Takes ownership of the scene lane, whose worker may still be starting.
let gpuHostedDesktop outer w h decorated uiFonts themeName overlay (scene: Render.Port option) =
    gpuHostedProc outer (Array.create gpuSurfMax gpuEmptyServerPort) w h decorated None uiFonts themeName (Some overlay) false scene |> ignore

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
    let rc = displayBrightness client v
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
