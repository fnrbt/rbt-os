module HvManager

// Identified by the host before the worker starts. No application title,
// vsock request or guest CID is consulted when selecting services.
type LinuxSpec =
    { Kind: HvLinuxKind
      Id: string
      Marking: HvVsock.Rwl1Marking }

let linuxSpec kind id label accent =
    { Kind = kind; Id = id; Marking = { Label = label; AccentRgb = accent; ForceSsd = true } }

let defaultLinux (boot: HvBootInput) =
    let kind = boot.LinuxKind
    match kind with
    | SystemLinux -> linuxSpec kind LinuxCompartments.SystemLinuxId "System Linux" LinuxCompartments.DefaultSystemLinuxAccent
    | ComponentLinux -> linuxSpec kind boot.ComponentId "Component Linux" 0x2563EBu
    | EphemeralLinux -> linuxSpec kind "ephemeral" "Ephemeral Linux" 0xD97706u

// Without scoped authority; LinuxExchange.listenPorts covers a scoped launch.
let private linuxPorts kind =
    match kind with
    | SystemLinux -> [| HvVsock.VSOCK_PORT_WAYLAND; HvVsock.VSOCK_PORT_PORTAL; HvVsock.VSOCK_PORT_SYSTEM_LINUX |]
    | ComponentLinux | EphemeralLinux -> [| HvVsock.VSOCK_PORT_WAYLAND |]

// State this launch's facts to the scoped-authority policy. The supervisor asks
// before any grant moves, and the VMM again for the endpoints that arrived.
// graphics is the port without its paste lane.
let private exchangeRoute (boot: HvBootInput) (spec: LinuxSpec) (graphics: GpuPort) (documents: 'Documents option)
                          (paste: Wire.Channel<unit> option) (agent: (HvAgentGrant * VmServer option) option) =
    let profile: LinuxExchange.Profile =
        { OptedIn = boot.ComponentExchange
          Target = boot.ComponentId; Machine = spec.Id
          Component = (boot.LinuxKind = ComponentLinux && spec.Kind = ComponentLinux)
          Appliance = boot.HomeAppliance; Presentation = boot.PresentationId
          Session = boot.LinuxSession; X11 = boot.LinuxX11
          GpuMode = boot.GpuMode; Transport = hvLinuxTransport boot
          Managed = (boot.Managed <> 0); MaxBoots = boot.MaxBoots; Repeats = boot.Repeats
          Agent = boot.Agent }
    let endpoint: LinuxExchange.Agent<VmServer> option =
        match agent with
        | None -> None
        | Some (HvAgentDesktop explicitPaste, server) -> Some { ExplicitPaste = explicitPaste; Server = server }
        | Some (HvAgentProof _, server) -> Some { ExplicitPaste = false; Server = server }
    let port = if gpuPortAvailable graphics then Some graphics else None
    LinuxExchange.route profile port documents paste endpoint

// Everything an accelerated appliance may hold besides its worker. With a disk it has
// one window port without a clipboard lane, and a presentation; without a disk, neither.
// The supervisor asks before any grant moves, and the VMM again about what arrived.
let private virglGrants (boot: HvBootInput) (spec: LinuxSpec) (disk: HvDiskPort option) (network: NdPort)
                        (graphics: GpuPort) (agent: (HvAgentGrant * VmServer option) option) : bool =
    // Only looks at a whole lane, as in startMachine.
    let struct (window, paste) = gpuSplitPaste graphics
    let windowed = gpuPortAvailable window
    boot.Virgl && hvVirglAdmits boot && spec.Kind = ComponentLinux && spec.Id = boot.ComponentId &&
    (not (ndPortValid network) || fwcfgFind "opt/fsc/hv/egress-any" <> 0) && Option.isNone agent && Option.isNone paste &&
    windowed = Option.isSome disk && windowed = (boot.PresentationId.Length <> 0)

// One bridge per worker lifetime (including guest resets). Only System Linux
// can acquire the System service. A component gets the portal only through
// scoped, an accepted exchangeRoute that runExchange alone supplies. Its Display
// then says who gets the graphics port, and the graphics argument is unused.
let private runLinux (scoped: LinuxExchange.Route<GpuPort, CapRpc.Value, Wire.Channel<unit>, VmServer> option)
                     (boot: HvBootInput) (spec: LinuxSpec) cid placement disk record network graphics display edu sound control agent =
    let struct (gpu, window) =
        match scoped with
        // An accelerated appliance's port is for its window, never a guest scanout.
        | None when boot.Virgl -> struct (gpuNoPort, graphics)
        | None -> struct (graphics, gpuNoPort)
        | Some route ->
            match route.Display with
            | LinuxExchange.Display.Gpu port -> struct (port, gpuNoPort)
            | LinuxExchange.Display.Window port -> struct (gpuNoPort, port)
    let scopedWindow = gpuPortAvailable window
    // A scoped guest with a virtual GPU has a private bridge that nothing can find.
    // A window worker finds its bridge by ID among the published ones; the desktop is
    // never told of a scoped window.
    let published = Option.isNone scoped || scopedWindow
    let run vsock fs = hvVmmProcEx boot placement disk record network gpu display edu sound control agent vsock fs
    // The managed acceptance harness uses synthetic, disjoint proof data;
    // it never receives a Home clipboard or document route.
    let authorized =
        if boot.ComponentExchange || Option.isSome scoped then
            Option.isSome scoped && Option.isSome control
        else
            match agent with
            | None -> true
            | Some (HvAgentDesktop explicitPaste, _) -> not explicitPaste && spec.Kind = SystemLinux
            | Some (HvAgentProof _, _) -> spec.Kind = SystemLinux || boot.Managed <> 0
    // Never run an opted-in guest without its worker, or a worker's guest as another.
    let accelerable =
        if not boot.Virgl then hvVirglAdmits boot
        else
            Option.isNone scoped && Option.isSome control && record = 0 &&
            Option.isNone display && Option.isNone edu && Option.isNone sound &&
            virglGrants boot spec disk network graphics agent
    // An accelerated appliance without a disk only renders on the host. It has no
    // window, Wayland bridge or vsock device.
    let headless = boot.Virgl && Option.isNone disk
    // Only the host's appliance flag or a scoped window route selects the
    // single-window lifecycle. The presentation just matches an appliance's guest
    // app_id: refuse either without the other, and an appliance outside its one
    // controlled component launch.
    let appliance = boot.HomeAppliance
    let dedicated = appliance || scopedWindow
    let presentable =
        (appliance && not headless) = (boot.PresentationId.Length <> 0) &&
        (not appliance ||
         (spec.Kind = ComponentLinux && boot.Managed = 0 && Option.isSome control && hvLinuxTransport boot))
    if not authorized || not accelerable || not presentable || boot.LinuxKind <> spec.Kind then false
    elif headless || not (hvLinuxTransport boot) || hvHwVendor () = HV_ARM64_EL2 then run None None
    else
        let system = spec.Kind = SystemLinux
        let wl = if dedicated then hvWaylandBridgeCreateDedicated () else hvWaylandBridgeCreate ()
        let service = if system && not (kIsNull wl) then hvSystemLinuxBridgeCreate () else kptrNull
        let ok =
            if kIsNull wl || (system && kIsNull service) then
                putS "[HV] Linux bridge creation failed\n"
                false
            else
                let vsock: HvVsockSpec =
                    { GuestCid = cid
                      ListenPorts =
                          (match scoped with
                           | None -> linuxPorts spec.Kind
                           | Some route ->
                               LinuxExchange.listenPorts HvVsock.VSOCK_PORT_WAYLAND HvVsock.VSOCK_PORT_PORTAL route.Display)
                      CompartmentId = spec.Id; Marking = spec.Marking
                      SystemLinuxBridge = service; WaylandBridge = wl
                      Presentation = boot.PresentationId
                      ScopedWindow = window
                      // The VMM adds the images it shares with the render device.
                      VirglImages = None
                      Documents = (match scoped with Some route -> Some route.Documents | None -> None)
                      PastePort = (match scoped with Some route -> route.PastePort | None -> None)
                      GarconPortal = boot.VenusGpu }
                let launch fs =
                    if system then hvSystemLinuxBridgePublish service
                    if published then
                        hvWaylandBridgePublish wl
                        putS "[HV] wayland bridge published (port 5000) "; putS spec.Marking.Label; nl ()
                    run (Some vsock) fs
                if not system then launch None
                else
                    match NixStore.exportClosure () with
                    | Some files -> launch (Some { Tag = NixStore.tag; ReadOnly = true; Files = files })
                    | None ->
                        putS "[HV-FS] System Linux package export failed\n"
                        false
        hvWaylandBridgeDestroy wl
        hvSystemLinuxBridgeDestroy service
        ok

/// Never carries scoped authority, so it refuses a ComponentExchange boot.
let runGuest (boot: HvBootInput) (spec: LinuxSpec) cid placement disk record network graphics display edu sound control agent =
    runLinux None boot spec cid placement disk record network graphics display edu sound control agent

// Runs in the isolated VMM and owns every grant it is passed. An agent launch
// left its paste lane with the supervisor; any other must still carry one. The
// guest gets only the endpoints in the accepted route.
let private runExchange (documents: CapRpc.Value option) (boot: HvBootInput) (spec: LinuxSpec) cid placement disk network port control agent =
    let struct (graphics, paste) = gpuSplitPaste port
    let ok =
        match exchangeRoute boot spec graphics documents paste agent with
        | None ->
            putS "[HV] component exchange grants rejected\n"
            false
        | Some route ->
            let supervised = Option.map (fun (server: VmServer) -> (HvAgentDesktop true, Some server)) route.Agent
            runLinux (Some route) boot spec cid placement disk 0 network gpuNoPort None None None control supervised
    // Tickets are single-use: closing one that has moved to a device worker is
    // refused, so this only closes what the launch never handed on.
    gpuClosePort graphics
    match paste with
    | Some lane ->
        let struct (tx, rx) = WireIpc.endpoints lane
        endpointCloseSend tx |> ignore
        endpointCloseRecv rx |> ignore
    | None -> ()
    Option.iter (fun route -> CapRpc.release route |> ignore) documents
    ok

// A plan carries exactly one launch grant per machine. IDs are for logging
// and selection within a connection, never a key into a host-wide table.
// A consumed launch grant is not reusable, even if its PID has been reused.
type Machine =
    { Number: int
      Linux: LinuxSpec
      Placement: int array
      Disk: HvDiskPort option
      Network: NdPort
      Graphics: GpuPort
      Agent: (HvAgentGrant * VmServer option) option }

type private Domain =
    { Boot: HvBootInput
      Machines: Machine list
      Memory: int64<bytes>
      CpuLimit: int }

type private Account = { mutable Reserved: int64<bytes>; mutable CPUs: int }
type private Slot =
    { Config: Machine
      mutable State: int
      mutable Faulted: bool // a consumed vmRetiredFailed; State is then vmStopped
      mutable Owner: VmOwner option }

let private moveMachine (machine: Machine) child =
    let wantsGraphics = gpuPortAvailable machine.Graphics
    let network = ndMovePort machine.Network child true
    let graphics = if wantsGraphics then gpuMovePort machine.Graphics child else gpuNoPort
    let agent =
        match machine.Agent with
        | Some (grant, Some port) ->
            match hvAgentMoveServer port child true with
            | Some bound -> Some (Some (grant, Some bound))
            | None -> None
        | grant -> Some grant
    let disk =
        match machine.Disk with
        | Some port -> hvDiskMove port child true
        | None -> None
    match disk, agent with
    | disk, Some grant when disk.IsSome = machine.Disk.IsSome && ndPortValid network = ndPortValid machine.Network &&
                            (not wantsGraphics || gpuPortAvailable graphics) ->
        Some { machine with Disk = disk; Network = network; Graphics = graphics; Agent = grant }
    | _ -> None

let private runMachine (boot: HvBootInput, machine: Machine, documents: CapRpc.Worker option, port: VmServer) =
    let control = { Id = machine.Number; Port = port; State = vmCreated
                    Starting = true; MaxBoots = boot.MaxBoots; Abandoned = false; Retired = true
                    Await = 0<vmop>; Target = 0 }
    let ok =
        if not (hvTakeBootMedia boot.Media) then false
        else
            let cid = 3UL + uint64 machine.Number
            let retired =
                if boot.ComponentExchange then
                    runExchange (Option.map CapRpc.remote documents) boot machine.Linux cid machine.Placement machine.Disk
                                machine.Network machine.Graphics (Some control) machine.Agent
                else
                    runGuest boot machine.Linux cid machine.Placement machine.Disk 0
                             machine.Network machine.Graphics None None None (Some control) machine.Agent
            hvReleaseBootMedia boot.Media
            retired
    // Closes only what no device worker took.
    if boot.Virgl then
        hvCloseVirgl boot
        gpuClosePort machine.Graphics
    vmReply port (if ok then vmExited elif control.Retired then vmRetiredFailed else vmFailed) |> ignore

// Only desktop passes exchange, accelerated or documents. Every other launch path
// refuses a ComponentExchange or Virgl boot here, before any grant moves. A worker
// port in boot is used up even if the start fails.
let private startMachine (boot: HvBootInput) (slot: Slot) exchange accelerated (documents: CapRpc.Worker option) =
    let config = slot.Config
    let allowed =
        if exchange <> boot.ComponentExchange || accelerated <> boot.Virgl || not (hvVirglAdmits boot) then false
        elif accelerated then
            Option.isNone documents &&
            virglGrants boot config.Linux config.Disk config.Network config.Graphics config.Agent
        elif not exchange then Option.isNone documents
        else
            // Only looks at a whole lane, which still moves inside the port.
            let struct (graphics, paste) = gpuSplitPaste slot.Config.Graphics
            Option.isSome (exchangeRoute boot slot.Config.Linux graphics documents paste slot.Config.Agent)
    if not allowed then
        putS (if boot.Virgl || accelerated then "[HV] accelerated launch denied\n"
              else "[HV] component exchange launch denied\n")
    let struct (peer, server) = vmLinkOpen ()
    let mutable shared = 0L<procidentity>
    let wire child =
        match vmBindServer server child with
        | None -> None
        | Some bound ->
            match moveMachine slot.Config child with
            | Some grant ->
                // Transferable: the VMM binds the route to its vsock worker. A failed
                // transfer fails the spawn; it never starts a VM without documents.
                let route =
                    match documents with
                    | None -> Some None
                    | Some worker -> Option.map Some (CapRpc.tryWireClient worker child true)
                match route with
                | Some wired ->
                    // Likewise for the render worker. Share the media last.
                    let struct (moved, sent) = hvMoveVirgl boot child
                    if moved && hvShareBootMedia boot.Media child then
                        shared <- child
                        Some (sent, grant, wired, bound)
                    else None
                | None -> None
            | None -> None
    let identity =
        if not allowed || not peer.Connected then 0L<procidentity>
        else spawnWithEndpointWiring "hv-vmm" 0 (heapSize 1048576L<bytes>) 0L<bytes> wire runMachine
    if identity = 0L<procidentity> then
        if shared <> 0L<procidentity> then hvReclaimBootMedia boot.Media shared
        hvCloseVirgl boot
        vmLinkClose peer
        vmFailed
    else
        slot.Owner <- Some { Worker = identity; Peer = peer }
        let result = syncUntil (endpointRecvEvent peer.Replies) (deadlineInMs 30000L<ms>)
        if result = vmRunning then vmRunning
        else
            if result = vmRetiredFailed then
                if vmOwnerClose { Worker = identity; Peer = peer } then slot.Owner <- None
            else vmLinkClose peer
            vmFailed

let private retireSlot (slot: Slot) =
    let ok =
        match slot.Owner with
        | None -> slot.State = vmCreated || slot.State = vmFailed
        | Some owner ->
            let result =
                if slot.State = vmStopped then vmExited
                elif rtProcRetired owner.Worker then endpointTryRecv owner.Peer.Replies
                else vmRpc owner.Peer vmDestroy 0
            let retired = vmOwnerClose owner
            retired && (result = vmExited || result = vmRetiredFailed)
    if ok then
        slot.Owner <- None
        slot.State <- vmStopped
    else slot.State <- vmFailed
    ok

// The boot composer may own several independent live slots. Keep the
// worker identity with the control link until the retirement fence.
type Instance = private Instance of Slot

let startInstance boot machine =
    let slot = { Config = machine; State = vmCreated; Faulted = false; Owner = None }
    slot.State <- startMachine boot slot false false None
    if slot.State = vmRunning then Some (Instance slot)
    else
        retireSlot slot |> ignore
        None

let instanceExit (Instance slot) =
    match slot.Owner with
    | Some owner -> Retired owner.Worker
    | None -> Never

let stopInstance (Instance slot) = retireSlot slot

// HvCompose.placement for the slot after its three Linux kinds, so a console
// does not start on the same CPUs as System Linux when there are others.
let private consoleNumber = 3
let private consolePlacement (boot: HvBootInput) =
    let count = boot.CpuCount
    let baseCpu = if hvConcurrentVcpus boot < rtOnlineCpus then 1 else 0
    Array.init count (fun i -> baseCpu + (i + consoleNumber * count) % (rtOnlineCpus - baseCpu))

// Exactly the profile hvConsoleBoot builds. Anything that selects a bridge, an
// agent, a test device or another display belongs to a different launch path.
let private consoleProfile (boot: HvBootInput) =
    boot.Mode = 2 && boot.PciProfile && not (hvLinuxTransport boot) && not boot.ComponentExchange &&
    not boot.Virgl && Option.isNone boot.VirglWorker &&
    boot.LinuxKind = ComponentLinux && not boot.LinuxSession && not boot.LinuxX11 &&
    boot.CpuCount >= 1 && boot.CpuCount <= 8 && boot.MaxBoots >= 1 && boot.Repeats = 1 &&
    boot.Managed = 0 && not boot.ManagedLifecycle && not boot.BridgeXhci && not boot.Viommu &&
    not boot.XhciTest && not boot.PauseTest && not boot.RingProbe && not boot.EduProbe &&
    not boot.ConsoleSync && not boot.Agent && boot.FbMode = 0 && boot.GpuMode > 0 && boot.Sound = 0 &&
    hvBootInputSize boot.Media = 0<bytes>

/// Start one console guest. Ok means the worker acknowledged vmRunning, not
/// that the guest finished booting. Error true means nothing of the launch
/// survives, so the lease can be closed and its disk reused. Error false means
/// retirement was not confirmed: do not reuse the disk. The caller must hold
/// the boot media, and keeps the lease open until the instance has stopped.
/// On Error the caller still owns the graphics port and must close it; that
/// closes nothing if the port already moved to the worker.
let startConsole (boot: HvBootInput) (lease: HvDiskLease option) (graphics: GpuPort) : Result<Instance, bool> =
    if not (consoleProfile boot) || not (gpuPortAvailable graphics) then
        putS "[VM] console launch denied\n"
        Error true
    else
        let machine: Machine =
            { Number = consoleNumber; Linux = defaultLinux boot; Placement = consolePlacement boot
              Disk = Option.map hvDiskForChild lease; Network = ndNoPort
              Graphics = graphics; Agent = None }
        let slot = { Config = machine; State = vmCreated; Faulted = false; Owner = None }
        slot.State <- startMachine boot slot false false None
        if slot.State = vmRunning then Ok (Instance slot)
        else Error (retireSlot slot)

/// Current state: vmRunning, vmSuspended or vmStopping while live, vmCrashed
/// while a crashed guest still owns its slot, vmStopped after a clean exit,
/// vmFailed after any failure. vmStopped and vmFailed repeat on later calls;
/// vmCrashed is queried again. stopInstance must confirm retirement in every
/// case before the lease or disk is released. This can block for the
/// vmRpc timeout (30 s) if the worker is busy; a timeout ends the session and
/// reports vmFailed.
let consoleState (Instance slot) : int =
    match slot.Owner with
    | Some owner when slot.State <> vmStopped && slot.State <> vmFailed ->
        // If the worker has already retired, this reads its queued last word.
        let result = vmRpc owner.Peer vmQuery 0
        if result = vmExited then slot.State <- vmStopped
        elif result = vmRetiredFailed then
            // The reply is consumed, so record its retirement fence for
            // retireSlot and keep the failure separately.
            slot.State <- vmStopped
            slot.Faulted <- true
        elif result = vmRunning || result = vmSuspended || result = vmStopping || result = vmCrashed then slot.State <- result
        else slot.State <- vmFailed
    | _ -> ()
    if slot.Faulted then vmFailed else slot.State

// A desktop owns one launch, not a management domain. Use the same
// controlled worker and retirement fence, including for a private RAM
// disk. In particular, never drain unrelated live applications' pools.
// documents is the trusted supervisor's Powerbox client route, accepted only
// with a ComponentExchange boot. It is consumed; teardown stays with its creator.
let desktop (boot: HvBootInput) machine cancel (exchange: (VmLink * (unit -> unit)) option) (documents: CapRpc.Worker option) =
    let slot = { Config = machine; State = vmCreated; Faulted = false; Owner = None }
    slot.State <- startMachine boot slot boot.ComponentExchange boot.Virgl documents
    let mutable healthy = slot.State = vmRunning
    match slot.Owner with
    | Some owner when healthy ->
        let mutable closed = false
        let wait = Choose(endpointRecvEvent owner.Peer.Replies,
                          Wrap(endpointRecvEvent cancel, fun x -> closed <- true; x))
        let mutable running = true
        while running do
            let events =
                match exchange with
                | Some (peer, _) when peer.Connected ->
                    if endpointTrySend peer.Requests (int hvExchangeAwait) = 1 then
                        Choose(wait, Wrap(endpointRecvEvent peer.Replies, fun x ->
                            if x <> hvExchangeReady then vmLinkClose peer
                            vmRunning))
                    else
                        vmLinkClose peer
                        wait
                | _ -> wait
            let state = syncUntil events deadlineNever
            if closed then running <- false
            elif state = vmRunning then
                match exchange with
                | Some (peer, refresh) when peer.Connected -> refresh ()
                | _ -> ()
            else
                running <- false
                healthy <- state = vmExited
                if state = vmExited || state = vmRetiredFailed then slot.State <- vmStopped
    | _ -> ()
    // Closes a route that was refused before it moved, and nothing otherwise.
    Option.iter (fun worker -> CapRpc.release (CapRpc.remote worker) |> ignore) documents
    retireSlot slot && healthy

let private manage (domain: Domain) (server: VmServer) =
    let account = { Reserved = 0L<bytes>; CPUs = 0 }
    let mutable slots = []
    for spec in domain.Machines do
        slots <- { Config = spec; State = vmVacant; Faulted = false; Owner = None } :: slots
    let ram = int64 domain.Boot.RamMiB * 1048576L<bytes>
    let cpus = domain.Boot.CpuCount
    let inactive (slot: Slot) =
        match slot.Owner with
        | None -> slot.State = vmVacant || slot.State = vmStopped
        | Some _ -> false
    let release (slot: Slot) =
        if inactive slot then vmDenied
        elif not (retireSlot slot) then vmFailed
        else
            account.Reserved <- account.Reserved - ram
            account.CPUs <- account.CPUs - cpus
            vmStopped
    let command (slot: Slot) op count =
        if op = vmCreateSlot then
            if slot.State <> vmVacant then vmBadState
            elif ram <= 0L<bytes> || cpus <= 0 || ram > domain.Memory - account.Reserved || cpus > domain.CpuLimit - account.CPUs then vmNoCapacity
            else
                account.Reserved <- account.Reserved + ram
                account.CPUs <- account.CPUs + cpus
                slot.State <- vmCreated
                vmCreated
        elif inactive slot then vmDenied
        elif op = vmDestroy then release slot
        elif op = vmStartSlot && slot.State = vmCreated then
            let result = startMachine domain.Boot slot false false None
            slot.State <- result
            if result = vmFailed && Option.isNone slot.Owner then release slot |> ignore
            result
        else
            match slot.Owner with
            | None -> if op = vmQuery then slot.State else vmBadState
            | Some owner ->
                let telemetry = op = vmProgress || op = vmNetworkReady || op = vmAwaitBeat || op = vmAwaitNetwork
                if slot.State = vmFailed then vmFailed
                elif slot.State = vmStopped then (if telemetry then vmExited else vmStopped)
                elif telemetry || op = vmAwaitChange || op = vmAwaitStopped || op = vmQuery || op = vmPause || op = vmResume || op = vmReset || op = vmShutdown ||
                     (op = vmLifecycleInput && domain.Boot.ManagedLifecycle && slot.Config.Number = 0) then
                    let result = vmRpc owner.Peer op count
                    if result = vmExited || result = vmRetiredFailed then
                        slot.State <- vmStopped
                        if result = vmRetiredFailed then vmFailed elif telemetry then vmExited else vmStopped
                    else
                        if result = vmFailed || (not telemetry && result < vmDenied) then slot.State <- result
                        result
                else vmBadState
    let mutable serve = true
    while serve do
        let word = syncUntil (endpointRecvEvent server.Commands) deadlineNever
        if word < 0 then serve <- false
        else
            let op = (word &&& 255) * 1<vmop>
            let selector = word >>> 8
            if op = vmLeave then serve <- false
            else
                let mutable answer = vmDenied
                if op = vmUsage then answer <- int (account.Reserved / 1048576L<bytes>)
                elif op = vmCpuUsage then answer <- account.CPUs
                elif op = vmEnumerate then
                    answer <- 0
                    for slot in slots do
                        if slot.State <> vmStopped then answer <- answer ||| (1 <<< slot.Config.Number)
                else
                    let advancing = op = vmAwaitBeat || op = vmAwaitNetwork
                    let number = if advancing then selector &&& 255 else selector
                    let count = if advancing then selector >>> 8 else 0
                    for slot in slots do
                        if number = slot.Config.Number && (not advancing || count > 0) then answer <- command slot op count
                if not (vmReply server answer) then serve <- false
    // A lost client has the same cleanup obligations as an explicit close.
    for slot in slots do
        if not (inactive slot) then release slot |> ignore
    account.Reserved = 0L<bytes> && account.CPUs = 0

let private managerProc (domain: Domain, port: VmServer) =
    let ok =
        if not (hvTakeBootMedia domain.Boot.Media) then false
        else
            let clean = manage domain port
            hvReleaseBootMedia domain.Boot.Media
            clean
    vmReply port (if ok then vmStopped else vmFailed) |> ignore

let private launch (domain: Domain) =
    let struct (peer, server) = vmLinkOpen ()
    let mutable shared = 0L<procidentity>
    let wire child =
        match vmBindServer server child with
        | None -> None
        | Some bound ->
            let mutable grants = []
            let mutable ok = true
            for spec in domain.Machines do
                match moveMachine spec child with
                | Some g -> grants <- g :: grants
                | None -> ok <- false
            if ok && hvShareBootMedia domain.Boot.Media child then
                shared <- child
                Some ({ domain with Machines = grants }, bound)
            else None
    let identity =
        if not peer.Connected then 0L<procidentity>
        else spawnWithEndpointWiring "vm-manager" 0 (heapSize 524288L<bytes>) 0L<bytes> wire managerProc
    if identity = 0L<procidentity> then
        if shared <> 0L<procidentity> then hvReclaimBootMedia domain.Boot.Media shared
        vmLinkClose peer
        None
    else Some { Peer = peer; Worker = identity }

let private finish (owner: VmOwner) =
    let result = vmRpc owner.Peer vmLeave 0
    vmOwnerClose owner && result = vmStopped

// The acceptance client uses only the public management protocol. No VMM
// pointer, process lookup, transport ring or guest memory is visible here.
let private exercise (boot: HvBootInput) operator apps (left: VmLink) (right: VmLink) =
    let mutable ok = true
    let expect port op number expected =
        if ok then
            let result = vmRpc port op number
            if result <> expected then
                putS "[MANAGER] mismatch op="
                putd (int op)
                putS " guest="
                putd number
                putS " expected="
                putd expected
                putS " got="
                putd result
                nl ()
                ok <- false
    let advance op port number count =
        if ok then
            let sample = vmRpc port op ((count <<< 8) ||| number)
            if sample >= vmDenied || sample < count then
                putS "[MANAGER] progress failed guest="
                putd number
                nl ()
                ok <- false
    let progress port number count = advance vmAwaitBeat port number count
    let sample port number =
        if not ok then 0
        else
            let beat = vmRpc port vmProgress number
            if beat < vmDenied then beat
            else
                putS "[MANAGER] failed to sample guest "; putd number; nl ()
                ok <- false
                0
    let appReady peer =
        expect peer vmAppReady 0 vmAppExited
    let appReadyBoth () =
        match apps with
        | Some (a, b) -> appReady a; appReady b
        | None -> ()
    let exerciseApp peer =
        expect peer vmAppStart 1 vmAppRunning
        if ok then
            let state = vmRpc peer vmAppStatus 1
            ok <- state < vmDenied && state &&& vmAppStateMask = vmAppRunning
        if ok then
            let state = vmRpc peer vmAppStop 1
            ok <- state < vmDenied && state &&& (vmAppStateMask ||| vmAppReaped) = (vmAppExited ||| vmAppReaped)
        if not ok then putS "[MANAGER] surviving guest app failed\n"
    let mark text = if ok then putS text
    let split = boot.Managed = 2
    expect left vmEnumerate 0 (if split then 1 else 3)
    expect right vmEnumerate 0 (if split then 2 else 3)
    expect left vmCreateSlot 2 vmDenied
    if split then
        expect left vmCreateSlot 1 vmDenied
        expect right vmCreateSlot 0 vmDenied
    expect left vmCreateSlot 0 vmCreated
    expect left vmCreateSlot 0 vmBadState
    expect right vmCreateSlot 1 vmCreated
    expect left vmUsage 0 (if split then boot.RamMiB else 2 * boot.RamMiB)
    expect left vmCpuUsage 0 (if split then boot.CpuCount else 2 * boot.CpuCount)
    expect left vmStartSlot 0 vmRunning
    expect right vmStartSlot 1 vmRunning
    progress left 0 2
    progress right 1 2
    // Discard any probe in flight when the slower guest first became live.
    // The next full attempt must run with both interfaces configured.
    advance vmAwaitNetwork left 0 2
    advance vmAwaitNetwork right 1 2
    appReadyBoth ()
    mark "[MANAGER] ready both\n"
    if boot.GpuMode > 0 then progress right 1 10
    let observePause () =
        mark "[MANAGER] paused 0\n"
        if split then expect right vmResume 0 vmDenied
        let frozen = sample left 0
        progress right 1 3
        expect left vmProgress 0 frozen
    match operator with
    | None ->
        expect left vmPause 0 vmSuspended
        observePause ()
        expect left vmPause 0 vmBadState
        expect left vmResume 0 vmRunning
        mark "[MANAGER] resumed 0\n"
    | Some gate when ok ->
        // Only this test composer holds both manager ports. Ring 3 gets
        // a fresh channel, with a narrower contract even in shared mode.
        let struct (peer, server) = vmLinkOpen ()
        let client =
            if peer.Connected then
                umStartClient gate (OperatorImage.create ()) { Send = peer.Requests; Receive = peer.Replies }
            else None
        match client with
        | None ->
            vmLinkClose peer
            ok <- false
        | Some job ->
            let mutable serving = true
            let mutable paused = false
            let mutable resumed = false
            let mutable denied = 0
            let mutable deniedApp = 0
            let mutable appOps = 0
            while serving && ok do
                let word = syncUntil (endpointRecvEvent server.Commands) (deadlineInMs 10000L<ms>)
                if word = ENDPOINT_CLOSED then serving <- false
                elif word < 0 then ok <- false
                else
                    let op = (word &&& 255) * 1<vmop>
                    let target = word >>> 8
                    let reply =
                        if op = vmAppStart || op = vmAppStatus || op = vmAppStop then
                            // This bridge receives only the first application's
                            // client grant. The selector never resolves a peer.
                            match apps with
                            | Some (app, _) when target = 0 ->
                                let value = vmRpc app op 1
                                if value < vmDenied then
                                    appOps <- appOps ||| (if op = vmAppStart then 1 elif op = vmAppStatus then 2 else 4)
                                value
                            | _ ->
                                deniedApp <- deniedApp + 1
                                vmDenied
                        elif target <> 0 || (op <> vmQuery && op <> vmProgress && op <> vmPause && op <> vmResume) then
                            denied <- denied + 1
                            vmDenied
                        else vmRpc left op 0
                    if op = vmPause && reply = vmSuspended then
                        paused <- true
                        observePause ()
                    elif op = vmResume && reply = vmRunning then
                        resumed <- true
                        mark "[MANAGER] resumed 0\n"
                    if not (vmReply server reply) then ok <- false
            vmLinkClose peer
            let retired = umJoinClient job
            ok <- ok && retired && paused && resumed && denied = 3 &&
                  (Option.isNone apps || (deniedApp = 3 && appOps = 7))
            mark "[MANAGER] RBT ring3 operator: pause/resume, denied peer, destroy and enumeration PASS\n"
            if Option.isSome apps then mark "[MANAGER] RBT ring3 operator: app start/status/stop, denied peer PASS\n"
    | Some _ -> ()
    progress left 0 2
    let resetAndRecover request acknowledged =
        mark request
        let survivor = sample right 1
        expect left vmReset 0 vmRunning
        mark acknowledged
        progress left 0 2
        // Count only progress during the actual recovery interval. Waiting
        // for the peer here would hide a stall that ended at recovery.
        sample right 1 - survivor
    let reset () = resetAndRecover "[MANAGER] reset request 0\n" "[MANAGER] reset 0\n"
    let expectReservation () =
        expect left vmUsage 0 (if split then boot.RamMiB else 2 * boot.RamMiB)
        expect left vmCpuUsage 0 (if split then boot.CpuCount else 2 * boot.CpuCount)
    let window name leftMin rightMin =
        if ok then
            putS "[MANAGER-LIFECYCLE] begin "; putS name; nl ()
            let started = nowMs ()
            let start0 = sample left 0
            let start1 = sample right 1
            // The guest publishes one checksum per CPU per second. Include
            // several periods even when four guest workers share two CPUs.
            syncUntil Never (deadlineInMs 8000L<ms>) |> ignore
            let beats0 = sample left 0 - start0
            let beats1 = sample right 1 - start1
            putS "[MANAGER-LIFECYCLE] end "; putS name
            putS " elapsed-ms="; putd (int (nowMs () - started))
            putS " guest0="; putd beats0; putS " guest1="; putd beats1; nl ()
            let enough0 = if leftMin = 0 then beats0 = 0 else beats0 >= leftMin
            if not enough0 || beats1 < rightMin then ok <- false
    if boot.ManagedLifecycle then
        window "contended" 2 2
        mark "[MANAGER-LIFECYCLE] request crash 0\n"
        expect left vmLifecycleInput 0 vmRunning
        if ok then
            // Linux drains the entire panic backtrace over the ordered
            // virtual UART before requesting reset. Observe the hardware
            // transition, not a console string, within the boot budget.
            let state = vmRpc left vmAwaitChange 0
            if state <> vmCrashed then
                putS "[MANAGER-LIFECYCLE] expected crash state, got "; putd state; nl ()
                ok <- false
        mark "[MANAGER-LIFECYCLE] crashed 0\n"
        expect left vmResume 0 vmBadState
        expect left vmStartSlot 0 vmBadState
        expect left vmLifecycleInput 0 vmBadState
        expectReservation ()
        expect right vmQuery 1 vmRunning
        window "survivor" 0 2
        let started = nowMs ()
        let peer = reset ()
        let elapsed = nowMs () - started
        expect left vmResume 0 vmBadState
        expect left vmLifecycleInput 0 vmBadState
        if ok then
            putS "[MANAGER-LIFECYCLE] recovered 0 elapsed-ms="; putd (int elapsed)
            putS " peer-heartbeats="; putd peer; nl ()
        window "recovered" 2 2
    else
        reset () |> ignore
        match apps with
        | Some (app, _) -> appReady app
        | None -> ()
        if boot.MaxBoots = 3 && not boot.Agent && boot.GpuMode = 0 then
            // Cut the suspended boot without resuming it or asking Linux to
            // shut down. The VMM fences its devices and does a fresh START
            // using the same disk grant. The sibling never changes state.
            expect left vmPause 0 vmSuspended
            mark "[MANAGER] power-cycle held 0\n"
            let frozen = sample left 0
            expect left vmStartSlot 0 vmBadState
            if split then expect right vmReset 0 vmDenied
            expect right vmQuery 1 vmRunning
            progress right 1 3
            expect left vmProgress 0 frozen
            expect left vmQuery 0 vmSuspended
            resetAndRecover "[MANAGER] power-cycle request 0\n" "[MANAGER] power-cycle started 0\n" |> ignore
            expect left vmQuery 0 vmRunning
            expect left vmResume 0 vmBadState
            expect left vmStartSlot 0 vmBadState
            expect left vmReset 0 vmBadState
            if split then
                expect right vmReset 0 vmDenied
                expect left vmReset 1 vmDenied
            expectReservation ()
            expect right vmQuery 1 vmRunning
            mark "[MANAGER] power-cycle recovered 0\n"
    expect left vmDestroy 0 vmStopped
    mark "[MANAGER] destroyed 0\n"
    for op in [vmQuery; vmProgress; vmPause; vmResume; vmReset; vmShutdown; vmDestroy; vmStartSlot] do
        expect left op 0 vmDenied
    expect left vmCreateSlot 0 vmBadState
    expect left vmEnumerate 0 (if split then 0 else 2)
    expect left vmUsage 0 (if split then 0 else boot.RamMiB)
    expect left vmCpuUsage 0 (if split then 0 else boot.CpuCount)
    mark "[MANAGER] stale commands denied 0\n"
    progress right 1 (if boot.GpuMode > 0 then 10 else 2)
    match apps with
    | Some (_, app) when ok -> exerciseApp app
    | _ -> ()
    if boot.PciProfile then
        expect right vmShutdown 1 vmStopping
        let state = if ok then vmRpc right vmAwaitStopped 1 else vmFailed
        if ok && state <> vmStopped then
            putS "[MANAGER] power button not acknowledged\n"
            ok <- false
        mark "[MANAGER] shutdown 1\n"
    else expect right vmShutdown 1 vmBadState
    expect right vmDestroy 1 vmStopped
    mark "[MANAGER] destroyed 1\n"
    expect right vmUsage 0 0
    expect right vmCpuUsage 0 0
    expect right vmEnumerate 0 0
    ok

// Exercise the same protocol with a budget that fits exactly one grant.
// A refused reservation must not consume the slot or change either counter.
let private exerciseBudget (boot: HvBootInput) peer =
    let ok =
        vmRpc peer vmCreateSlot 0 = vmCreated &&
        vmRpc peer vmCreateSlot 1 = vmNoCapacity &&
        vmRpc peer vmStartSlot 1 = vmDenied &&
        vmRpc peer vmUsage 0 = boot.RamMiB && vmRpc peer vmCpuUsage 0 = boot.CpuCount &&
        vmRpc peer vmDestroy 0 = vmStopped &&
        vmRpc peer vmCreateSlot 1 = vmCreated && vmRpc peer vmDestroy 1 = vmStopped &&
        vmRpc peer vmUsage 0 = 0 && vmRpc peer vmCpuUsage 0 = 0
    if ok then putS "[MANAGER] overcommit denied, budget recovered\n"
    ok

let private runManagers (boot: HvBootInput) operator apps (a: Machine) (b: Machine) =
    let domain n machines =
        let cpus = if boot.ManagerCpus > 0 then boot.ManagerCpus else boot.CpuCount * n
        let mib = if boot.ManagerMiB > 0 then boot.ManagerMiB else boot.RamMiB * n
        { Boot = boot; Machines = machines; CpuLimit = cpus; Memory = int64 mib * 1048576L<bytes> }
    if boot.Managed = 1 then
        match launch (domain 2 [a; b]) with
        | None -> false
        | Some owner ->
            let ok =
                if (boot.ManagerCpus > 0 && boot.ManagerCpus < 2 * boot.CpuCount) ||
                   (boot.ManagerMiB > 0 && boot.ManagerMiB < 2 * boot.RamMiB) then exerciseBudget boot owner.Peer
                else exercise boot operator apps owner.Peer owner.Peer
            finish owner && ok
    elif boot.Managed = 2 then
        match launch (domain 1 [a]) with
        | None -> false
        | Some left ->
            let ok =
                match launch (domain 1 [b]) with
                | None -> false
                | Some right ->
                    let passed = exercise boot operator apps left.Peer right.Peer
                    finish right && passed
            finish left && ok
    else false

let run (boot: HvBootInput) operator (a: Machine) (b: Machine) =
    match a.Agent, b.Agent with
    | None, None when not boot.Agent -> runManagers boot operator None a b
    | Some (left, None), Some (right, None) when boot.Agent ->
        let struct (ap, av) = vmLinkOpen ()
        let struct (bp, bv) = vmLinkOpen ()
        let ok =
            ap.Connected && bp.Connected &&
            runManagers boot operator (Some (ap, bp))
                { a with Agent = Some (left, Some av) }
                { b with Agent = Some (right, Some bv) }
        vmLinkClose ap
        vmLinkClose bp
        ok
    | _ -> false
