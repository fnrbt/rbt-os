module HvCompose

// Only the boot composer sees the storage catalog or both sets of ports.
// The manager and each worker receive roots with their own subset already
// transferred; neither can use a selector to find additional host services.
type private Devices = { Network: NdPort; Graphics: GpuPort; Agent: HvAgentGrant option }
type private Plan =
    { Boot: HvBootInput; Devices: Devices[]
      Labels: int * int * int; Rollback: bool; Scan: RecvEndpoint; Ready: AcpiReady option
      Record: int; Edu: EduGrant option; Operator: Ring3Gate option; Sound: HvSoundPort option
      TriggerRing: int }

let private moveSound sound child =
    match sound with
    | None -> Some None
    | Some port -> Option.map Some (hvSoundMove port child true)

// A backend takes a terminal grant. A later instance, even on the same
// subnet and with the same PID, needs a fresh registration and data ports.
let private moveDevices (devices: Devices[]) child framebuffer =
    let mutable ok = true
    let moved = Array.map (fun ports ->
        let net = ndMovePort ports.Network child true
        let gpu = if framebuffer then gpuBindFramebufferPort ports.Graphics child else gpuMovePort ports.Graphics child
        if ndPortValid ports.Network <> ndPortValid net || gpuPortAvailable ports.Graphics <> gpuPortAvailable gpu then ok <- false
        { ports with Network = net; Graphics = gpu }) devices
    if ok then Some moved else None

let private placement (boot: HvBootInput) offset =
    let count = boot.CpuCount
    let cpus = Array.zeroCreate<int> count
    // Reserve the BSP for devices only when all vCPUs can still run at once.
    let baseCpu = if hvConcurrentVcpus boot < rtOnlineCpus then 1 else 0
    for i in 0 .. count - 1 do cpus.[i] <- baseCpu + (i + offset * count) % (rtOnlineCpus - baseCpu)
    cpus

// Only diagnostics with a whole-graph baseline may reap and drain pools.
let private settle ready =
    let limit = deadlineInMs 10000L<ms>
    let mutable last = pageFreeCount ()
    let mutable stable = 0
    if acpiAwaitReady ready limit then
        while stable < 10 && not (deadlinePassed limit) do
            syncUntil Never (deadlineInMs 10L<ms>) |> ignore
            procReapDead ()
            let now = pageFreeCount ()
            if now <> last then stable <- 0 else stable <- stable + 1
            last <- now
    if stable < 10 then putS "[HV] stop: allocator did not settle after boot\n"
    stable >= 10

let private defaultLinuxVsockSpec (bridge: KPtr) (wlBridge: KPtr) : HvVsockSpec =
    { GuestCid = 3UL
      ListenPorts = [| HvVsock.VSOCK_PORT_WAYLAND; HvVsock.VSOCK_PORT_PORTAL; HvVsock.VSOCK_PORT_COKERNEL |]
      CompartmentId = LinuxCompartments.CoKernelId
      Marking =
        { Label = "CO-KERNEL"
          AccentRgb = LinuxCompartments.DefaultCoKernelAccent
          ForceSsd = true }
      CoKernelBridge = bridge
      WaylandBridge = wlBridge }

let private defaultLinuxFsSpec () : HvFsSpec =
    { Tag = HvFs.defaultNixTag
      ReadOnly = true
      Paths = [||] }

let private singleProc (boot: HvBootInput, cpus, disk, record, devices: Devices[], edu, sound) =
    if hvTakeBootMedia boot.Media then
        let display = if hvHwVendor () <> HV_NONE then hvFbOpen devices.[0].Graphics boot.FbMode else None
        let attachLinuxSlots = boot.Mode = 2 && not boot.PciProfile && not boot.PauseTest && not boot.EduProbe && not boot.Viommu
        let ckBridge = if attachLinuxSlots then hvCoKernelBridgeCreate () else kptrNull
        let wlBridge = if attachLinuxSlots then hvWaylandBridgeCreate () else kptrNull
        if attachLinuxSlots && not (kIsNull ckBridge) then
            hvCoKernelBridgePublish ckBridge
            putS "[HV] cokernel bridge published (port 5002)\n"
        if attachLinuxSlots && not (kIsNull wlBridge) then
            hvWaylandBridgePublish wlBridge
            putS "[HV] wayland bridge published (port 5000)\n"
        let vsock = if attachLinuxSlots then Some (defaultLinuxVsockSpec ckBridge wlBridge) else None
        let fs = if attachLinuxSlots then Some (defaultLinuxFsSpec ()) else None
        let mutable i = 0
        while i < boot.Repeats do
            let ports = devices.[i]
            let agent = Option.map (fun grant -> grant, None) ports.Agent
            if hvVmmProcEx boot cpus disk record ports.Network ports.Graphics display edu sound None agent vsock fs then i <- i + 1
            else i <- boot.Repeats
        if not (kIsNull wlBridge) then
            hvWaylandBridgeDestroy wlBridge
        if not (kIsNull ckBridge) then
            hvCoKernelBridgeDestroy ckBridge
        hvFbClose display
        hvReleaseBootMedia boot.Media

let private single (plan: Plan) (lease: HvDiskLease option) =
    let boot = plan.Boot
    let cpus = placement boot 0
    let mutable shared = 0L<procidentity>
    let wire child =
        let disk =
            match lease with
            | None -> Some None
            | Some provider ->
                match hvDiskMove (hvDiskForChild provider) child true with
                | Some d -> Some (Some d)
                | None -> None
        let ports = moveDevices plan.Devices child (boot.FbMode <> 0)
        match disk, ports, moveSound plan.Sound child with
        | Some port, Some devices, Some sound when hvShareBootMedia boot.Media child ->
            shared <- child
            hvMoveEdu plan.Edu child
            Some (boot, cpus, port, plan.Record, devices, plan.Edu, sound)
        | _ -> None
    let id = spawnWithEndpointWiring "hv-vmm" 0 (heapSize 4194304L<bytes>) 0L<bytes> wire singleProc
    if id = 0L<procidentity> then
        if shared <> 0L<procidentity> then hvReclaimBootMedia boot.Media shared
        putS "[HV] scoped VMM spawn failed\n"
    else
        while not (rtProcRetired id) do syncUntil Never (deadlineInMs 10L<ms>) |> ignore

let private managed (plan: Plan) first second =
    let boot = plan.Boot
    let machine id provider (ports: Devices) : HvManager.Machine =
        { Number = id; Placement = placement boot id; Disk = Some (hvDiskForChild provider)
          Network = ports.Network; Graphics = ports.Graphics; Agent = Option.map (fun g -> g, None) ports.Agent }
    putS "[MANAGER] domains="; putd boot.Managed; nl ()
    match hvDiskOpen second with
    | None -> false
    | Some right ->
        // Right has validated its own backing. Roll back left before
        // opening it; no manager or worker can perform this operation.
        let rolledBack =
            if not plan.Rollback then true
            elif hvDiskRollback first then
                putS "[HV] COW guest 0 rolled back\n"
                true
            else
                putS "[HV] COW guest 0 rollback failed\n"
                false
        let result =
            if not rolledBack then false
            else
                match hvDiskOpen first with
                | None -> false
                | Some left ->
                    let ok = HvManager.run boot plan.Operator (machine 0 left plan.Devices.[0]) (machine 1 right plan.Devices.[1])
                    hvDiskClose left && ok
        hvDiskClose right && result

let private compose (plan: Plan) =
    if plan.TriggerRing <> 0 then
        putS "[HV] co-kernel lazy standby\n"
        syncUntil (Recv plan.TriggerRing) deadlineNever |> ignore
        putS "[HV] co-kernel lazy wake — booting Linux VM\n"
    let boot = plan.Boot
    if hvTakeBootMedia boot.Media then
        match hvDiskResolveBoot plan.Labels plan.Scan with
        | Some disks when boot.Managed <> 0 ->
            let ok =
                match disks.First, disks.Second with
                | Some a, Some b when boot.FbMode = 0 && boot.MaxBoots >= 2 && settle plan.Ready ->
                    bufPoolDrain ()
                    let high = pageGuestHighFree ()
                    let before = pageFreeCount ()
                    let guards = pageGuardTablePages
                    let resident = hvResidentCpuPages ()
                    let clean = managed plan a b
                    procReapDead ()
                    bufPoolDrain ()
                    let delta = hvResidentCpuPages () - resident
                    let returned = pageFreeCount () + delta + pageGuardTablePages - guards
                    putS "[MANAGER] unreclaimed pages="; putd (before - returned); nl ()
                    clean && returned >= before && pageGuestHighFree () = high
                | _ -> false
            putS (if ok then "[MANAGER] PASS\n" else "[MANAGER] FAIL\n")
        | Some { First = backing; Second = None } when not plan.Rollback ->
            if boot.Repeats = 1 || settle plan.Ready then
                match backing with
                | None -> single plan None
                | Some partition ->
                    match hvDiskOpen partition with
                    | None -> putS "[HV] scoped disk provider startup failed\n"
                    | Some lease ->
                        single plan (Some lease)
                        if hvDiskClose lease then putS "[HV] scoped disk provider retired\n"
                        else putS "[HV] scoped disk provider not retired\n"
        | _ -> putS "[HV] guest disk selection rejected\n"
        hvReleaseBootMedia boot.Media
    else hvDiskReleaseLabels plan.Labels

// The boot composer packages one opaque installation for its chosen Home.
// Resolve the one-shot storage publication once, not on each launch. Neither
// the VMM nor its agent ever receives a catalog, labels or a host RPC route.
type private Provision =
    | Pending of (int * int * int) * RecvEndpoint
    | Delegated of (int * int * int) * ProcIdentity
    | Installed of HvDiskGrant option
    | Unavailable

type Linux = private {
    Boot: HvBootInput
    Network: NdPort[]
    mutable Provision: Provision
    mutable Next: int
    mutable Current: ProcIdentity
    mutable Cancel: EndpointCtl
}

let linux (input: HvBootInput option) labels scan network =
    match input with
    | Some boot when boot.Mode = 2 && boot.Managed = 0 && boot.GpuMode > 0 &&
                     boot.Sound = 0 && not boot.EduProbe && not boot.PauseTest ->
        Some { Boot = boot; Network = network; Provision = Pending (labels, scan); Next = 0
               Current = 0L<procidentity>; Cancel = 0L<endpointctl> }
    | _ ->
        Option.iter (fun (boot: HvBootInput) -> hvReleaseBootMedia boot.Media) input
        hvDiskReleaseLabels labels
        if int64 scan <> 0L then endpointCloseRecv scan |> ignore
        for port in network do ndClosePort port
        putS "[LINUX] unsupported installation\n"
        None

let bindLinux installation child =
    match installation with
    | Some spec ->
        match spec.Provision with
        | Pending (labels, scan) ->
            let rx = if int64 scan = 0L then scan else endpointMoveRecv scan child false
            let ports = Array.map (fun port -> ndMovePort port child true) spec.Network
            if (int64 scan <> 0L && int64 rx = 0L) || Array.exists (fun p -> not (ndPortValid p)) ports ||
               not (hvShareBootMedia spec.Boot.Media child) then None
            else
                spec.Provision <- Delegated (labels, child)
                Some { spec with Network = ports; Provision = Pending (labels, rx) }
        | _ -> None
    | None -> None

let takeLinux installation =
    match installation with
    | Some spec ->
        match spec.Provision with
        | Pending (labels, scan) ->
            if not (hvTakeBootMedia spec.Boot.Media) then failwith "Linux media grant"
            spec.Provision <-
                match hvDiskResolveBoot labels scan with
                | Some { First = disk; Second = None } -> Installed disk
                | _ ->
                    putS "[LINUX] disk grant rejected\n"
                    Unavailable
        | _ -> ()
    | None -> ()

let private cancelLinux spec =
    if int64 spec.Cancel <> 0L then
        endpointRevoke spec.Cancel |> ignore
        spec.Cancel <- 0L<endpointctl>

let closeLinux installation =
    match installation with
    | Some spec ->
        cancelLinux spec
        match spec.Provision with
        | Delegated (labels, child) ->
            // Bootstrap closes its copy before scheduling any worker. A
            // retired reservation means copying or publishing Home failed.
            if rtProcRetired child then
                hvReclaimBootMedia spec.Boot.Media child
                hvDiskReleaseLabels labels
        | _ ->
            match spec.Provision with
            | Pending (labels, scan) ->
                hvDiskReleaseLabels labels
                if int64 scan <> 0L then endpointCloseRecv scan |> ignore
            | _ -> ()
            for i = spec.Next to spec.Network.Length - 1 do ndClosePort spec.Network.[i]
        spec.Provision <- Unavailable
        hvReleaseBootMedia spec.Boot.Media
    | None -> ()

type private Binding = {
    Target: CapRpc.Value
    Read: int
    Write: int
    Name: string
    Slot: int
}

let private binding environment name slot =
    match CapRpc.byName environment "resolve" (CapRpc.Text name) with
    | CapRpc.Remote _ as target ->
        match CapRpc.lookup target "read", CapRpc.lookup target "write" with
        | Some rd, Some wr when rd.Input = CapRpc.wordKind && rd.Output = CapRpc.bytesKind &&
                                wr.Input = CapRpc.bytesKind && wr.Output = CapRpc.wordKind ->
            Some { Target = target; Read = rd.Id; Write = wr.Id; Name = name; Slot = slot }
        | _ ->
            CapRpc.release target |> ignore
            None
    | _ -> None

// The launch supervisor alone resolves the two optional roles. No guest
// data is interpreted as a service name, a path, an RPC method or a handle.
let private exchange (peer: VmLink) (b: Binding) =
    let report direction n =
        putcLineAcquire ()
        putS "[LINUX] "; putS b.Name; putS direction; putd n; nl ()
        putcLineRelease ()
    if peer.Connected then
        match CapRpc.invoke b.Target b.Read (CapRpc.Word 0L) with
        | CapRpc.Bytes bytes ->
            let n = bufFrozenLength bytes
            let allowed = n > 0 && n <= int hvExchangeLimit
            let sent = allowed && bufFrozenSend4 peer.Requests (int hvExchangePoll) b.Slot bytes 0
            bufFrozenRelease bytes
            if sent then
                let result = syncUntil (endpointRecvEvent peer.Replies) (deadlineInMs 6000L<ms>)
                if result = hvExchangeImported then report " to Linux bytes=" n
                elif result = hvExchangeConfirmed then report " verified bytes=" n
                elif result = hvExchangeChanged then
                    let struct (ok, slot, handle, _) = endpointTryRead3 peer.Replies
                    let data = if ok = 1 then bufFrozenReceive peer.Replies handle else noFrozenBuf
                    let size = bufFrozenLength data
                    if slot = b.Slot && size > 0 && size <= int hvExchangeLimit then
                        match CapRpc.invoke b.Target b.Write (CapRpc.Bytes data) with
                        | CapRpc.Word count when count = int64 size -> report " from Linux bytes=" size
                        | _ -> report " refused bytes=" size
                    else vmLinkClose peer
                    bufFrozenRelease data
                elif result <> hvExchangeSame && result <> vmBadState && result <> vmDenied then
                    vmLinkClose peer
            elif allowed then vmLinkClose peer
        | _ -> ()

let private desktop (boot: HvBootInput, disk, network, graphics, environment, cancel) =
    bufCapStrict ()
    let start lease =
        let bindings =
            match environment with
            | Some env when boot.Agent -> [| binding env "clipboard" 1; binding env "document" 2 |]
            | _ -> [||]
        let run agent tick =
            let machine: HvManager.Machine =
                { Number = 0; Placement = placement boot 0; Disk = Option.map hvDiskForChild lease
                  Network = network; Graphics = graphics; Agent = agent }
            HvManager.desktop boot machine cancel tick
        let ok =
            if not boot.Agent then run None ignore
            else
                let struct (peer, server) = vmLinkOpen ()
                let ok = peer.Connected && run (Some (HvAgentDesktop, Some server)) (fun () ->
                    for b in bindings do Option.iter (exchange peer) b)
                vmLinkClose peer
                ok
        for b in bindings do Option.iter (fun value -> CapRpc.release value.Target |> ignore) b
        ok
    let ok =
        if not (hvTakeBootMedia boot.Media) then false
        else
            let result =
                match disk with
                | None -> start None
                | Some grant ->
                    match hvDiskOpen grant with
                    | None -> false
                    | Some lease ->
                        let clean = start (Some lease)
                        hvDiskClose lease && clean
            hvReleaseBootMedia boot.Media
            result
    Option.iter (fun route -> CapRpc.release route |> ignore) environment
    putS (if ok then "[LINUX] retired\n" else "[LINUX] launch or retirement failed\n")

// One active instance per installation. Network registrations are one-use;
// never silently downgrade an exhausted network grant to an offline guest.
let launchLinux installation client environment =
    let launch spec disk =
        cancelLinux spec
        let struct (ctl, _, cancel) = endpointCreate 2
        let mutable shared = 0L<procidentity>
        let wire child =
            let display = gpuMovePort client child
            let rx = endpointMoveRecv cancel child false
            let env =
                match environment with
                | Some route -> CapRpc.bindRoot route child
                | None -> None
            let net =
                if spec.Network.Length = 0 then ndNoPort
                else
                    let port = ndMovePort spec.Network.[spec.Next] child true
                    spec.Next <- spec.Next + 1
                    port
            if not (gpuPortAvailable display) || int64 rx = 0L || env.IsSome <> environment.IsSome ||
               (spec.Network.Length <> 0 && not (ndPortValid net)) || not (hvShareBootMedia spec.Boot.Media child) then None
            else
                shared <- child
                Some (spec.Boot, disk, net, display, env, rx)
        let id =
            if int64 ctl = 0L then 0L<procidentity>
            else spawnWithEndpointWiring "linux" 0 (heapSize 1048576L<bytes>) 131072L<bytes> wire desktop
        spec.Cancel <- ctl
        spec.Current <- id
        if int64 id = 0L then
            if int64 shared <> 0L then hvReclaimBootMedia spec.Boot.Media shared
            cancelLinux spec
        id
    let id =
        match installation with
        | Some spec when (int64 spec.Current = 0L || rtProcRetired spec.Current) &&
                         (spec.Network.Length = 0 || spec.Next < spec.Network.Length) ->
            match spec.Provision with
            | Installed disk -> launch spec disk
            | _ -> 0L<procidentity>
        | _ -> 0L<procidentity>
    if int64 id = 0L then
        gpuClosePort client
        Option.iter (fun route -> CapRpc.release route |> ignore) environment
        putS "[LINUX] launch denied\n"
    id

// Each slot receives its own payloads and import bytes. The sibling token
// range is supplied only to exercise denial; it conveys no endpoint.
let private agentGrant guest =
    if guest = 0 then
        { Guest = 0; TokenBase = 0x100; ProbeBase = 0x200
          Clipboard = { Bound = 64<bytes>; Seed = "agent13-guest-0-clipboard\n"; Input = "FSC clipboard to guest 0\n" }
          Exchange = { Bound = 256<bytes>; Seed = "agent13-guest-0-file\n"; Input = "FSC private file to guest 0\n" }
          Readme = "agent13-guest-0-share\n" }
    else
        { Guest = 1; TokenBase = 0x200; ProbeBase = 0x100
          Clipboard = { Bound = 64<bytes>; Seed = "agent13-guest-1-clipboard\n"; Input = "FSC clipboard to guest 1\n" }
          Exchange = { Bound = 256<bytes>; Seed = "agent13-guest-1-file\n"; Input = "FSC private file to guest 1\n" }
          Readme = "agent13-guest-1-share\n" }

let launchWithTrigger (triggerRing: int) (input: HvBootInput option) labels rollback scan ready (network: NdPort[]) graphics0 graphics1 record edu operator sound =
    let identity =
        match input with
        | None -> 0L<procidentity>
        | Some boot when boot.Sound <> 0 && Option.isNone sound ->
            putS "[HV] requested sound grant unavailable\n"
            hvReleaseBootMedia boot.Media
            0L<procidentity>
        | Some boot ->
            let display = boot.GpuMode > 0 || boot.FbMode > 0
            let count = if boot.Managed = 0 then boot.Repeats else 2
            let devices = Array.init count (fun i ->
                { Network = if network.Length = 0 then ndNoPort else network.[i]
                  Graphics = if not display then gpuNoPort elif i = 0 then graphics0 else graphics1
                  Agent = if boot.Agent then Some (HvAgentProof (agentGrant i)) else None })
            let missing (device: Devices) =
                (display && not (gpuPortAvailable device.Graphics)) ||
                ((network.Length <> 0 || boot.Managed <> 0) && not (ndPortValid device.Network))
            let mutable shared = 0L<procidentity>
            let wire child =
                let scanPort = if scan = 0L<recvendpoint> then scan else endpointMoveRecv scan child false
                if scan <> 0L<recvendpoint> && scanPort = 0L<recvendpoint> then None
                elif Array.exists missing devices then None
                else
                    match moveDevices devices child false, acpiBindReady ready child, moveSound sound child with
                    | Some moved, Some observed, Some audio when hvShareBootMedia boot.Media child ->
                        shared <- child
                        hvMoveEdu edu child
                        Some { Boot = boot; Devices = moved; Labels = labels; Rollback = rollback; Scan = scanPort
                               Ready = observed; Record = (if boot.Managed = 0 then record else 0); Edu = edu
                               Operator = operator; Sound = audio; TriggerRing = triggerRing }
                    | _ -> None
            let id = spawnWithEndpointWiring "hv-compose" 0 (heapSize 524288L<bytes>) 0L<bytes> wire compose
            if id = 0L<procidentity> && shared <> 0L<procidentity> then hvReclaimBootMedia boot.Media shared
            hvReleaseBootMedia boot.Media
            putS "[HV] opt/fsc/hv mode="; putd boot.Mode; putS " launch pid="; putd (int (procIdentityPid id)); nl ()
            id
    if identity = 0L<procidentity> then hvDiskReleaseLabels labels
    identity <> 0L<procidentity>

let launchLazy (triggerRing: int) (input: HvBootInput option) labels rollback scan ready (network: NdPort[]) graphics0 graphics1 record edu operator sound =
    launchWithTrigger triggerRing input labels rollback scan ready network graphics0 graphics1 record edu operator sound

let launch (input: HvBootInput option) labels rollback scan ready (network: NdPort[]) graphics0 graphics1 record edu operator sound =
    launchWithTrigger 0 input labels rollback scan ready network graphics0 graphics1 record edu operator sound
