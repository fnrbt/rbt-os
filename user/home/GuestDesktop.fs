module GuestDesktop

// The desktop of an RBT guest: the signed generation's compositor and shell, with
// Notes as its only application. It runs in a VM of its own (run), or in a proc
// under the host kernel (managedLauncher).
//
// Everything here belongs to the calling proc. A Notes window receives only its
// own GpuPort and storage client; the callbacks below never leave this heap.

/// Where every guest desktop starts: Prism, floating windows, motion on. Its user
/// changes this in its own Appearance menu, independently of the host.
[<Literal>]
let private InitialAppearance = "prism::::1:0:12"

[<Literal>]
let private NotesWidth = 540
[<Literal>]
let private NotesHeight = 380

// Room kept around the content for any theme's frame, and for a full panel above.
[<Literal>]
let private FrameLeft = 32
[<Literal>]
let private FrameTop = 88
[<Literal>]
let private FrameTrailing = 8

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

/// Borrows `packages` and `instance`; consumes `app`. However the desktop ends, the
/// Notes guest has retired when this returns or raises.
let private desktop (display: GpuPort) (width: int) (height: int) (packages: Wire.Transport option)
                    (instance: CompositImage.Instance) (app: GuestNotes.App option) : bool =
    let child = ref 0L<procidentity>
    // Borrowed copy of the live window's tickets. The compositor owns and closes
    // them; this is only for when it raises instead. Tickets are generation
    // checked, so closing one it already closed does nothing.
    let active = ref gpuEmptyServerPort
    let returned = ref false
    try
        try
            try
                // After Notes was read: a failure here may close the connection.
                Option.iter loadArt packages
                let labels =
                    match app with
                    | Some notes -> [| "Notes " + GuestNotes.version notes |]
                    | None -> [||]
                let launch (index: int) : GpuServerPort option =
                    match app with
                    | Some notes when index = 0 && (int64 child.Value = 0L || rtProcRetired child.Value) ->
                        // Free a closed Notes first: the budget covers only one.
                        if int64 child.Value <> 0L then procReapDead ()
                        let label = labels.[0]
                        let w = fit NotesWidth width FrameLeft
                        let h = fit NotesHeight height FrameTop
                        let struct (client, server) = wireWindow label (center w width FrameLeft) (center h height FrameTop) true
                        active.Value <- server
                        // Consumes client whether or not it succeeds.
                        let id = GuestNotes.start notes client w h
                        if int64 id = 0L then
                            gpuCloseServerPort server
                            active.Value <- gpuEmptyServerPort
                            say ("unavailable " + label)
                            None
                        else
                            child.Value <- id
                            say ("launched " + label)
                            Some server
                    | _ -> None
                let addServices =
                    match app with
                    | Some notes -> Some (fun (events: ResizeArray<Event>) -> GuestNotes.addRequests notes events)
                    | None -> None
                let closed =
                    gpuLayeredDesktopProc display width height InitialAppearance
                        { Server = instance; Launch = launch; Current = (fun () -> labels); Wayland = None; AddServices = addServices
                          Restyled = None; Clock = -(int64 (nowMs ())); Stats = localStats (); Reopen = (fun () -> false)
                          Pending = (if app.IsSome then 0 else -1)
                          Ready = (fun () -> say "ready") }
                returned.Value <- true
                closed
            finally
                // After a normal return the compositor has already closed the lanes.
                if not returned.Value then gpuCloseServerPort active.Value
        finally
            // The window lanes are closed, so the child is already ending.
            Option.iter GuestNotes.close app
    finally
        if int64 child.Value <> 0L then Proc.waitRetired child.Value deadlineNever |> ignore

/// Consumes `display` and `compositor`; borrows `packages`, the connection to the
/// generation that supplied the compositor. True only after a clean close.
let private host (display: GpuPort) (width: int) (height: int) (packages: Wire.Transport option)
                 (compositor: CompositImage.Instance option) (openApp: unit -> GuestNotes.App option) : bool =
    match compositor with
    | Some instance ->
        let closed =
            try
                let app = openApp ()
                if app.IsNone then say "no applications available"
                try desktop display width height packages instance app
                finally DesktopArt.release ()
            finally
                CompositImage.close instance
        if closed then say "closed"
        closed
    | None ->
        say "FAIL desktop unavailable"
        gpuClosePort display
        false

/// Run the desktop of a VM until its window closes. Consumes `display`; the caller
/// keeps `storage` and `generation`. True only after a clean close.
let run (minter: Ipc.RboMinter) (display: GpuPort) (width: int) (height: int)
        (storage: BlockPool.Catalog option) (generation: Wire.Transport option) : bool =
    bufCapStrict ()
    let compositor = Option.bind GuestNotes.openDesktop generation
    host display width height generation compositor (fun () ->
        match storage, generation with
        | Some catalog, Some packages -> GuestNotes.openApp minter catalog packages
        | _ -> None)

// ---- managed desktop ----------------------------------------------------------
//
// The same desktop in a proc of its own under the host kernel. That proc receives
// one window, one block volume, read access to one generation's packages and the
// sealed Notes bundle. It has no minter, gate, block pool or package store.

/// What the launcher starts. Both refs must come from one signature-checked
/// generation, and Code must be the bundle of Notes, sealed. The caller keeps its
/// own reference to Code, and serves the two channels.
type ManagedImage =
    { Display: GpuPort
      Width: int
      Height: int
      Notes: Packages.PackageRef
      Code: Ipc.TrustedRbo
      Compositor: Packages.PackageRef
      Storage: Wire.Channel<unit>
      Generation: Wire.Channel<unit> }

// Copied into the child's heap: scalars, text, and tickets which it holds itself.
type private ManagedRoot =
    { Window: GpuPort
      W: int
      H: int
      NotesRef: Packages.PackageRef
      NotesCode: Ipc.TrustedRbo
      CompositorRef: Packages.PackageRef
      BlockSend: SendEndpoint
      BlockReceive: RecvEndpoint
      ReadSend: SendEndpoint
      ReadReceive: RecvEndpoint }

// 64 MiB per semispace, plus the wallpaper budget: authenticating an 8 MiB
// compositor holds several temporary copies of it at once. Must stay equal to the
// VM's BootExt.nativeDesktopHeap (os/boot_ext_desktop.fs).
let private managedHeap (width: int) (height: int) : HeapSize = gpuLiveDesktopHeap 134217728L width height

let private managedStack () = 524288L<bytes>

// The largest Notes bundle that GenerationLoader admits.
[<Literal>]
let private NotesBundleBytes = 2097152L

// The one Notes proc, sized as PkgAppHost starts it: its heap and stack, then the
// guest's two semispaces and literals with the linked image, then two pages.
let private notesPages () : int =
    let guest = 2L * int64 PkgAppHost.semispace + 2L * NotesBundleBytes
    rtSpawnPageCost (heapSize 16777216L<bytes>) 262144L<bytes>
    + rtSpawnPageCost (heapSize (guest * 1L<bytes>)) 4096L<bytes>
    + 2

// The paintings are private buffers outside the heap. The allocator rounds the
// 4,096,000 bytes of each up to a run of 1024 pages.
let private artPages () : int = DesktopArt.count * 1024

/// Threads of one desktop: its own proc and its Notes.
[<Literal>]
let ManagedThreads = 2

/// Pages the launcher reserves for one desktop: the heap window and stack of its
/// own proc, its paintings, and everything its Notes proc may hold.
let managedPages (width: int) (height: int) : int =
    rtSpawnPageCost (managedHeap width height) (managedStack ()) + artPages () + notesPages ()

let private managedDesktop (root: ManagedRoot) : unit =
    match BlockProvider.mount BlockProvider.role (WireIpc.pair<unit> root.BlockSend root.BlockReceive) with
    | None ->
        rboRelease root.NotesCode
        say "FAIL storage did not mount"
    | Some catalog ->
        // No timeout: the serving proc may be busy starting another machine, and
        // revoking the lanes ends the wait.
        let packages = WireIpc.transport root.ReadSend root.ReadReceive 0
        let compositor = GuestNotes.openDesktopAs root.CompositorRef packages
        if compositor.IsNone then rboRelease root.NotesCode
        host root.Window root.W root.H (Some packages) compositor (fun () ->
            GuestNotes.openSealed root.NotesRef root.NotesCode catalog)
        |> ignore

let private managedMain (root: ManagedRoot) : unit =
    bufCapStrict ()
    if rboTake root.NotesCode then
        try managedDesktop root
        with ex -> say "FAIL desktop raised"
    else say "FAIL sealed Notes unavailable"
    // These do nothing for a ticket that has already closed.
    gpuClosePort root.Window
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
    if gpuPortAvailable window
       && int64 blockSend <> 0L && int64 blockReceive <> 0L
       && int64 readSend <> 0L && int64 readReceive <> 0L
       && rboShare image.Code child then
        let root : ManagedRoot =
            { Window = window; W = image.Width; H = image.Height
              NotesRef = image.Notes; NotesCode = image.Code; CompositorRef = image.Compositor
              BlockSend = blockSend; BlockReceive = blockReceive
              ReadSend = readSend; ReadReceive = readReceive }
        Some root
    else None

// None means that nothing was left running and `refund` was not called.
let private managedSpawn (image: ManagedImage) (refund: unit -> unit) : Launch.Instance option =
    // Taken before the move: only the holder of the port can look it up.
    let control = MachineWindows.requestControl image.Display
    let abort (child: ProcIdentity) =
        endpointAbort child
        rboReclaim image.Code child
    let id =
        if int64 control = 0L then 0L<procidentity>
        else
            spawnWithWiring "guest-desktop" 0 (managedHeap image.Width image.Height) (managedStack ())
                (managedWire image) managedMain abort
    if int64 id = 0L then None
    else
        let settled = [| false |]
        // Cancel makes the host desktop retire the window. That ends the guest's
        // compositor, whose proc then waits for its Notes window before it exits.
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
        // The desktop's proc starts Notes and outlives it (see desktop), so its
        // retirement also ends the thread of Notes.
        match scheduled with
        | Some started ->
            let notes : Launch.Instance = { Cancel = (fun () -> ()); Retired = started.Retired }
            Launch.schedule root (fun () -> Some notes) |> ignore
        | None -> ()
        scheduled

/// Launch the desktop as trusted code, isolation 0: a separate proc and heap, but
/// no hardware boundary. The calling proc must itself have opened Display with
/// MachineWindows, and owns the lifetime: Cancel revokes that window. After a
/// failure the caller must still close Display.
let managedLauncher () : Launch.Launcher<ManagedImage> =
    { Isolation = 0; Start = (fun image root -> managedStart image root) }
