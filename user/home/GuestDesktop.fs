module GuestDesktop

// The desktop of an RBT guest: the signed generation's compositor and shell, with
// the apps of its signed catalog. It runs in a VM of its own (run), or in a proc
// under the host kernel (managedLauncher).
//
// Everything here belongs to the calling proc. An app's window receives only its own
// GpuPort, storage client and render delegation; the callbacks below never leave
// this heap.

/// Where every guest desktop starts: Prism, floating windows, motion on. Its user
/// changes this in its own Appearance menu, independently of the host.
[<Literal>]
let private InitialAppearance = "prism::::1:0:12"

// Room kept around the content for any theme's frame, and for a full panel above.
[<Literal>]
let private FrameLeft = 32
[<Literal>]
let private FrameTop = 88
[<Literal>]
let private FrameTrailing = 8
/// Distance of the second window from the lower right corner.
[<Literal>]
let private SecondMargin = 32

let private say (text: string) =
    putS "[GUEST-DESKTOP] "
    putS text
    nl ()

/// Content extent that fits between the reserved edges.
let private fit (wanted: int) (extent: int) (before: int) : int =
    max CompositWire.MinContent (min wanted (extent - before - FrameTrailing))

/// Content origin: centered, but never under the reserved leading edge.
let private center (size: int) (extent: int) (before: int) : int =
    max before (min ((extent - size) / 2) (extent - size - FrameTrailing))

/// Content origin of the next window: the first centered, the second at the lower
/// right and the third at the upper left.
let private place (live: int) (w: int) (h: int) (width: int) (height: int) : struct (int * int) =
    if live = 0 then struct (center w width FrameLeft, center h height FrameTop)
    elif live = 1 then
        struct (max FrameLeft (width - w - SecondMargin), max FrameTop (height - h - SecondMargin))
    else struct (FrameLeft, FrameTop)

/// Counters of this proc only: its share of one CPU and its own heap.
let private localStats () : unit -> Composit.Shell.Services.Stats =
    let identity = currentProcIdentity ()
    let started = int64 (nowMs ())
    let runTicks () : int64 =
        let counters = rtProcScopedStats identity
        int64 counters.RunTicks
    let previousRun = ref (runTicks ())
    let previousAt = ref (int64 (cycles ()))
    fun () ->
        let ran = runTicks ()
        let at = int64 (cycles ())
        let elapsed = at - previousAt.Value
        let used = ran - previousRun.Value
        previousRun.Value <- ran
        previousAt.Value <- at
        let usage = if elapsed <= 0L || used <= 0L then 0.0 else float (min used elapsed) / float elapsed
        { CpuUsage = usage
          Uptime = max 0L (int64 (nowMs ()) - started) / 1000L
          MemUsed = int64 (gcUsedBytes ())
          MemTotal = int64 (gcSemispaceBytes ()) }

/// Hold the generation's paintings in this proc. Each is optional: DesktopArt draws
/// a matte for one that is absent or invalid. The caller releases them.
let private loadArt (packages: Wire.Transport) : unit =
    for art = 0 to DesktopArt.count - 1 do
        DesktopArt.adopt art (GenerationRead.painting packages (DesktopArt.fileName art)) |> ignore

/// The typefaces of one guest desktop: Frames for its window frames, drawn in this
/// proc, and Raw, the files of the same Inter 400 and 600, for its managed shell
/// and apps. Both are None where everything draws with its embedded Noto. Mono is
/// the optional code face, for the apps that are signed for one.
type private Typography =
    { Frames: DesktopHost.UiFonts option
      Raw: (byte[] * byte[]) option
      Mono: byte[] option }

let private embeddedFonts (reason: string) : Typography =
    say ("fonts fallback=Noto Sans reason=" + reason)
    { Frames = None; Raw = None; Mono = None }

/// Lucida of the given weight, a bitmap face for the wm2 style only. Optional.
let private lucida (catalog: Fonts.Catalog) (weight: int) : Rbt.Renderer.Text.FontData option =
    let view = Fonts.grant catalog (Fonts.filterByFamilies ["Lucida"])
    match Fonts.matchQuery view "Lucida" weight false with
    | None -> None
    | Some info ->
        match Fonts.readFace view info.Handle with
        | Some bytes when Rbt.Renderer.Pcf.isPcfData bytes ->
            // Parsing a malformed file can raise.
            try Some (Rbt.Renderer.Text.loadPcf bytes) with ex -> None
        | _ -> None

/// Both files as scalable faces, or None. The registry keeps the arrays but only
/// reads them, so the same ones can still be offered to managed guests.
let private scalable (regular: byte[]) (semibold: byte[])
    : (Rbt.Renderer.Text.FontData * Rbt.Renderer.Text.FontData) option =
    // Parsing a malformed file can raise.
    try
        let registry = WebFont.create ()
        let face (bytes: byte[]) : Rbt.Renderer.Text.FontData option =
            let handle = WebFont.register registry bytes
            if handle < 3 then None else WebFont.scalableFace registry handle
        match face regular, face semibold with
        | Some r, Some s -> Some (r, s)
        | _ -> None
    with ex -> None

/// Choose from an open pack, which is only read here. All parts of the guest get
/// Inter, or none does.
let private chooseFonts (catalog: Fonts.Catalog) : Typography =
    match Fonts.uiFaces (Fonts.grant catalog (Fonts.filterByGenerics [Fonts.SansSerif])) with
    | None -> embeddedFonts "no usable Inter 400 and 600"
    | Some (regular, semibold) ->
        match scalable regular semibold with
        | None -> embeddedFonts "malformed Inter"
        | Some (regularFace, semiboldFace) ->
            let title = lucida catalog 700
            let menu = lucida catalog 400
            let mono = Fonts.monoFace (Fonts.grant catalog (Fonts.filterByGenerics [Fonts.Monospace]))
            putS "[GUEST-DESKTOP] fonts selected=Inter regular="; putd regular.Length
            putS " semibold="; putd semibold.Length
            putS " lucida="; putd (if title.IsSome then 1 else 0)
            nl ()
            let frames : DesktopHost.UiFonts =
                { Regular = regularFace; Bold = semiboldFace; Wm2Title = title; Menu = menu }
            { Frames = Some frames; Raw = Some (regular, semibold); Mono = mono }

/// Read the generation's optional font pack, once. It is released again before this
/// returns: the faces are copies in this heap.
let private loadFonts (packages: Wire.Transport) : Typography =
    let pack = GenerationRead.fontPack packages
    if pack = noFrozenBuf then embeddedFonts "no font pack"
    else
        try
            match Fonts.openCatalog pack with
            | None -> embeddedFonts "malformed font pack"
            | Some catalog -> chooseFonts catalog
        finally
            bufFrozenRelease pack

/// Borrows `packages` and `instance`; consumes `apps`. However the desktop ends,
/// every app has retired when this returns or raises.
let private desktop (display: GpuPort) (width: int) (height: int) (packages: Wire.Transport option)
                    (instance: CompositImage.Instance) (apps: GuestApps.Apps option) : bool =
    try
        // After the apps were read: a failure here may close the connection.
        Option.iter loadArt packages
        let typography =
            match packages with
            | Some connection -> loadFonts connection
            | None -> embeddedFonts "no package connection"
        Option.iter (fun opened -> GuestApps.setFaces opened typography.Raw typography.Mono) apps
        let catalog =
            match apps with
            | Some opened -> GuestApps.catalog opened
            | None -> [||]
        let labels = Array.map (fun (app: GenerationLoader.App) -> app.Label) catalog
        let launch (index: int) : GpuServerPort option =
            match apps with
            | Some opened when index >= 0 && index < catalog.Length ->
                let w = fit catalog.[index].Width width FrameLeft
                let h = fit catalog.[index].Height height FrameTop
                let struct (x, y) = place (GuestApps.live opened) w h width height
                GuestApps.launch opened index x y w h
            | _ -> None
        let addServices =
            match apps with
            | Some opened -> Some (fun (events: ResizeArray<Event>) -> GuestApps.addRequests opened events)
            | None -> None
        gpuLayeredDesktopProc display width height typography.Frames InitialAppearance
            { Server = instance; Launch = launch; Current = (fun () -> labels); Wayland = None; AddServices = addServices
              Restyled = None; UiFaces = typography.Raw; Clock = -(int64 (nowMs ())); Stats = localStats (); Reopen = (fun () -> false)
              Pending = (if apps.IsSome then 0 else -1)
              Ready = (fun () -> say "ready") }
    finally
        // The compositor has already closed the window lanes, unless it raised.
        // This closes any that are left.
        Option.iter GuestApps.close apps

/// Consumes `display` and `compositor`; borrows `packages`, the connection to the
/// generation that supplied the compositor. True only after a clean close.
let private host (display: GpuPort) (width: int) (height: int) (packages: Wire.Transport option)
                 (compositor: CompositImage.Instance option) (openApps: unit -> GuestApps.Apps option) : bool =
    match compositor with
    | Some instance ->
        let closed =
            try
                // An older compositor may support only the legacy size.
                let struct (w, h) = WindowGuest.negotiate instance width height
                let apps = openApps ()
                if apps.IsNone then say "no applications available"
                try desktop display w h packages instance apps
                finally DesktopArt.release ()
            finally
                CompositImage.close instance
        if closed then say "closed"
        closed
    | None ->
        say "FAIL desktop unavailable"
        gpuClosePort display
        false

// Does nothing for a ticket that has already closed.
let private closeRender (render: Wire.Channel<unit> option) : unit =
    match render with
    | Some channel ->
        let struct (tx, rx) = WireIpc.endpoints channel
        endpointCloseSend tx |> ignore
        endpointCloseRecv rx |> ignore
    | None -> ()

/// Run the desktop of a VM until its window closes. Consumes `display` and
/// `render`, its optional render channel; the caller keeps `storage` and
/// `generation`. True only after a clean close.
let run (minter: Ipc.RboMinter) (display: GpuPort) (width: int) (height: int)
        (storage: BlockPool.Catalog option) (generation: Wire.Transport option)
        (render: Wire.Channel<unit> option) : bool =
    bufCapStrict ()
    let held : GuestApps.Sealed[] ref = ref [||]
    try
        let compositor = Option.bind GuestApps.openDesktop generation
        host display width height generation compositor (fun () ->
            match storage, generation with
            | Some catalog, Some packages ->
                held.Value <- GuestApps.receive minter packages
                GuestApps.openApps held.Value catalog render
            | _ -> None)
    finally
        // Every app has retired by now.
        GuestApps.release held.Value
        closeRender render

// ---- managed desktop ----------------------------------------------------------
//
// The same desktop in a proc of its own under the host kernel. That proc receives
// one window, one block volume, read access to one generation's packages, the
// sealed app bundles and perhaps a render channel. It has no minter, gate, block
// pool or package store.

/// What the launcher starts. All refs must come from one signature-checked
/// generation, and Apps must be its whole catalog, sealed. The caller keeps its own
/// references to the bundles, and serves the channels.
type ManagedImage =
    { Display: GpuPort
      Width: int
      Height: int
      Apps: GuestApps.Sealed[]
      Compositor: Packages.PackageRef
      Storage: Wire.Channel<unit>
      Generation: Wire.Channel<unit>
      Render: Wire.Channel<unit> option }

// Copied into the child's heap: scalars, text, and tickets which it holds itself.
type private ManagedRoot =
    { Window: GpuPort
      W: int
      H: int
      Items: GuestApps.Sealed[]
      CompositorRef: Packages.PackageRef
      BlockSend: SendEndpoint
      BlockReceive: RecvEndpoint
      ReadSend: SendEndpoint
      ReadReceive: RecvEndpoint
      RenderSend: SendEndpoint // zero without a render channel
      RenderReceive: RecvEndpoint }

// 64 MiB per semispace, plus the wallpaper budget: authenticating an 8 MiB
// compositor holds several temporary copies of it at once. Must stay equal to the
// VM's BootExt.nativeDesktopHeap (os/boot_ext_desktop.fs).
let private managedHeap (width: int) (height: int) : HeapSize = gpuLiveDesktopHeap 134217728L width height

let private managedStack () = 524288L<bytes>

// A buffer is a run of 2^n pages.
let private bufferPages (bytes: int64) : int =
    let mutable pages = 1
    while int64 pages * 4096L < bytes do pages <- pages * 2
    pages

/// The input method, opened by NativeInput: "native-ime" in tools/build/b.
[<Literal>]
let private ImeActor = 14

// One app window, sized as PkgAppHost starts it: its heap and stack; the guest's two
// semispaces and literals; the linked image, which can be larger than its bundle;
// every frame of its surface; a render envelope and its copy, 256 KiB each; the heap of
// its input method, which runs on the window's own thread; two candidate panels, as the
// compositor holds the old one until it has accepted the new; and eight pages for the
// control and block pages and blocks in transit.
let private windowPages (width: int) (height: int) : int =
    let guest = 2L * int64 PkgAppHost.semispace + int64 PkgAppHost.maxBytes
    rtSpawnPageCost (heapSize 16777216L<bytes>) 262144L<bytes>
    + rtSpawnPageCost (heapSize (guest * 1L<bytes>)) 4096L<bytes>
    + bufferPages (2L * int64 PkgAppHost.maxBytes)
    + RawSurface.slotCount * bufferPages (int64 width * int64 height * 4L)
    + 2 * bufferPages 262144L
    + rtActorPageCost ImeActor
    + 2 * bufferPages (int64 ImeWire.maxWidth * int64 ImeWire.maxHeight * 4L)
    + 8

// The sealed bundles of the largest catalog, and the scratch page of the stores.
let private catalogPages () : int = SignedApps.maxApps * bufferPages (int64 SignedApps.maxAppBytes) + 1

// The shell's two scenes, and two frames at the desktop's size: a replacement for
// its base, and the surface it draws on.
let private shellPages (width: int) (height: int) : int =
    2 * bufferPages (int64 ShellWire.MaxFrameBytes) + 2 * bufferPages (int64 width * int64 height * 4L)

// The paintings are private buffers outside the heap. The allocator rounds the
// 4,096,000 bytes of each up to a run of 1024 pages.
let private artPages () : int = DesktopArt.count * 1024

// The font pack is another such buffer, held beside the paintings while the faces
// load. The largest that GenerationRead accepts, 384 pages, takes a run of 512.
[<Literal>]
let private FontPages = 512

/// Threads of one desktop: its own proc and GuestApps.MaxWindows apps.
[<Literal>]
let ManagedThreads = 4

/// Pages the launcher reserves for one desktop: the heap window and stack of its
/// own proc, its paintings, font pack, frames and bundles, and everything that the
/// procs of its apps may hold.
let managedPages (width: int) (height: int) : int =
    rtSpawnPageCost (managedHeap width height) (managedStack ()) + artPages () + FontPages
    + shellPages width height + catalogPages () + GuestApps.MaxWindows * windowPages width height

let private managedRender (root: ManagedRoot) : Wire.Channel<unit> option =
    if int64 root.RenderSend = 0L then None
    else Some (WireIpc.pair<unit> root.RenderSend root.RenderReceive)

let private managedDesktop (root: ManagedRoot) : unit =
    match BlockProvider.mount BlockProvider.role (WireIpc.pair<unit> root.BlockSend root.BlockReceive) with
    | None -> say "FAIL storage did not mount"
    | Some catalog ->
        // No timeout: the serving proc may be busy starting another machine, and
        // revoking the lanes ends the wait.
        let packages = WireIpc.transport root.ReadSend root.ReadReceive 0
        let compositor = GuestApps.openDesktopAs root.CompositorRef packages
        host root.Window root.W root.H (Some packages) compositor (fun () ->
            GuestApps.openApps root.Items catalog (managedRender root))
        |> ignore

let private managedMain (root: ManagedRoot) : unit =
    bufCapStrict ()
    if GuestApps.take root.Items then
        try managedDesktop root
        with ex -> say "FAIL desktop raised"
        // Every app has retired by now.
        GuestApps.release root.Items
    else say "FAIL sealed apps unavailable"
    // These do nothing for a ticket that has already closed.
    gpuClosePort root.Window
    closeRender (managedRender root)
    endpointCloseSend root.BlockSend |> ignore
    endpointCloseRecv root.BlockReceive |> ignore
    endpointCloseSend root.ReadSend |> ignore
    endpointCloseRecv root.ReadReceive |> ignore

// Called by the spawn, which retires whatever has moved if this returns None.
let private managedWire (image: ManagedImage) (child: ProcIdentity) : ManagedRoot option =
    let struct (blockTx, blockRx) = WireIpc.endpoints image.Storage
    let struct (readTx, readRx) = WireIpc.endpoints image.Generation
    let window = gpuBindPort image.Display child
    let blockSend = endpointMoveSend blockTx child false
    let blockReceive = endpointMoveRecv blockRx child false
    let readSend = endpointMoveSend readTx child false
    let readReceive = endpointMoveRecv readRx child false
    let struct (renderSend, renderReceive) =
        match image.Render with
        | Some channel ->
            let struct (tx, rx) = WireIpc.endpoints channel
            struct (endpointMoveSend tx child false, endpointMoveRecv rx child false)
        | None -> struct (0L<sendendpoint>, 0L<recvendpoint>)
    if gpuPortAvailable window
       && int64 blockSend <> 0L && int64 blockReceive <> 0L
       && int64 readSend <> 0L && int64 readReceive <> 0L
       && (image.Render.IsNone || (int64 renderSend <> 0L && int64 renderReceive <> 0L))
       && GuestApps.share image.Apps child then
        let root : ManagedRoot =
            { Window = window; W = image.Width; H = image.Height
              Items = image.Apps; CompositorRef = image.Compositor
              BlockSend = blockSend; BlockReceive = blockReceive
              ReadSend = readSend; ReadReceive = readReceive
              RenderSend = renderSend; RenderReceive = renderReceive }
        Some root
    else None

// None means that nothing was left running and `refund` was not called.
let private managedSpawn (image: ManagedImage) (refund: unit -> unit) : Launch.Instance option =
    // Taken before the move: only the holder of the port can look it up.
    let control = MachineWindows.requestControl image.Display
    let abort (child: ProcIdentity) =
        endpointAbort child
        GuestApps.reclaim image.Apps child
    let id =
        if int64 control = 0L then 0L<procidentity>
        else
            spawnWithWiring "guest-desktop" 0 (managedHeap image.Width image.Height) (managedStack ())
                (managedWire image) managedMain abort
    if int64 id = 0L then None
    else
        let settled = [| false |]
        // Cancel makes the host desktop retire the window. That ends the guest's
        // compositor, whose proc then waits for its app windows before it exits.
        let instance : Launch.Instance =
            { Cancel = (fun () -> endpointRevoke control |> ignore)
              Retired = (fun () ->
                if not settled.[0] && rtProcRetired id then
                    settled.[0] <- true
                    endpointRevoke control |> ignore
                    // Free the proc's own stack and heap before refunding them.
                    procReapDead ()
                    refund ()
                settled.[0]) }
        Some instance

let private managedStart (image: ManagedImage) (root: Launch.Root) : Launch.Instance option =
    let pages = managedPages image.Width image.Height
    let reserved =
        if pages <= 0 || (Launch.available root).Threads < ManagedThreads then None
        else Launch.reservePages root pages
    match reserved with
    | None ->
        say "refused: page or thread budget"
        None
    | Some release ->
        let running = [| false |]
        let scheduled =
            Launch.schedule root (fun () ->
                let instance = managedSpawn image release
                running.[0] <- instance.IsSome
                instance)
        // None after a spawn means that the root was revoked meanwhile. Launch
        // then still tracks the proc, whose retirement refunds the pages.
        if not running.[0] then release ()
        // The desktop's proc starts its apps and outlives them (see desktop), so its
        // retirement also ends their threads.
        match scheduled with
        | Some started ->
            for i = 1 to GuestApps.MaxWindows do
                let app : Launch.Instance = { Cancel = (fun () -> ()); Retired = started.Retired }
                Launch.schedule root (fun () -> Some app) |> ignore
        | None -> ()
        scheduled

/// Launch the desktop as trusted code, isolation 0: a separate proc and heap, but
/// no hardware boundary. The calling proc must itself have opened Display with
/// MachineWindows, and owns the lifetime: Cancel revokes that window. After a
/// failure the caller must still close Display.
let managedLauncher () : Launch.Launcher<ManagedImage> =
    { Isolation = 0; Start = (fun image root -> managedStart image root) }
