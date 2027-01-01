module HvCompose

// Only the boot composer sees the storage catalog or both sets of ports.
// The manager and each worker receive roots with their own subset already
// transferred; neither can use a selector to find additional host services.
type private Devices = { Network: NdPort; Graphics: GpuPort; Agent: HvAgentGrant option }
type private Plan =
    { Boot: HvBootInput; Devices: Devices[]
      Labels: int * int * int; Rollback: bool; Scan: RecvEndpoint; Ready: AcpiReady option
      Record: int; Edu: EduGrant option; Operator: Ring3Gate option; Sound: HvSoundPort option
      TriggerRing: int; DesktopSession: bool }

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
    if acpiAwaitReady ready limit then
        procReapDead ()
        true
    else
        putS "[HV] stop: ACPI not ready after boot\n"
        false

let private singleProc (boot: HvBootInput, cpus, disk, record, devices: Devices[], edu, sound) =
    if hvTakeBootMedia boot.Media then
        let display = if hvHwVendor () <> HV_NONE then hvFbOpen devices.[0].Graphics boot.FbMode else None
        let profile = HvManager.defaultLinux boot
        let mutable i = 0
        while i < boot.Repeats do
            let ports = devices.[i]
            let agent = Option.map (fun grant -> grant, None) ports.Agent
            if HvManager.runGuest boot profile 3UL cpus disk record ports.Network ports.Graphics display edu sound None agent then
                i <- i + 1
            else i <- boot.Repeats
        hvFbClose display
        hvReleaseBootMedia boot.Media

// A directly requested component or ephemeral desktop still shares the
// allocator with Home. Use the same controlled worker, grant transfer and
// retirement fence as an on-demand session, not the standalone diagnostic
// which drains global buffers and requires an otherwise quiescent host.
let private desktopOnce (plan: Plan) lease =
    let boot = plan.Boot
    let ports = plan.Devices.[0]
    let machine: HvManager.Machine =
        { Number = 0; Linux = HvManager.defaultLinux boot; Placement = placement boot 0
          Disk = Option.map hvDiskForChild lease; Network = ports.Network
          Graphics = ports.Graphics; Agent = None }
    match HvManager.startInstance boot machine with
    | None -> putS "[HV] desktop session start failed\n"
    | Some instance ->
        syncUntil (HvManager.instanceExit instance) deadlineNever |> ignore
        if HvManager.stopInstance instance then putS "[HV] desktop session retired\n"
        else putS "[HV] desktop session retirement failed\n"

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
        Proc.waitRetired id deadlineNever |> ignore

let private managed (plan: Plan) first second =
    let boot = plan.Boot
    let machine id provider (ports: Devices) : HvManager.Machine =
        let profile =
            if id = 0 then HvManager.linuxSpec ComponentLinux "component-0" "Component Linux 0" 0x2563EBu
            else HvManager.linuxSpec ComponentLinux "component-1" "Component Linux 1" 0x0D9488u
        { Number = id; Linux = profile; Placement = placement boot id; Disk = Some (hvDiskForChild provider)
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

// Only DesktopHome holds this ring. Copy the host policy into an IPC
// message: never pass process-local strings to another moving heap. The
// caller and composer each own a reference until acknowledgement/timeout.
// Returns 0 unavailable, 1 ok/running, 2 refused/not running.
let private requestLinux ring op (id: string) (label: string) (accent: uint32) =
    let printable (s: string) limit =
        let mutable valid = s.Length > 0 && s.Length <= limit
        let mutable i = 0
        while valid && i < s.Length do
            valid <- s.[i] >= ' ' && s.[i] <= '~'
            i <- i + 1
        valid
    if ring = 0 || not (printable id 48 && printable label 32) ||
       id = LinuxCompartments.SystemLinuxId || accent > 0xFFFFFFu then 0
    else
        let msg = msgAlloc (24 + id.Length + label.Length)
        if msg = 0 then 0
        else
            msgWriteI32 msg 0 op
            msgWriteI32 msg 4 (int accent)
            msgWriteI32 msg 8 id.Length
            msgWriteI32 msg 12 label.Length
            msgWriteI32 msg 16 (getMyPid ())
            msgWriteI32 msg 20 0
            let p = msgPayloadK msg
            for i = 0 to id.Length - 1 do kWr8 p ((24 + i) * 1<bytes>) (int id.[i])
            for i = 0 to label.Length - 1 do kWr8 p ((24 + id.Length + i) * 1<bytes>) (int label.[i])
            msgAddRef msg
            let status =
                if ringTryWriteWake ring (hvRingPack msg) <> 1 then
                    msgRelease msg
                    0
                elif Proc.waitUntil (fun () -> msgReadI32 msg 20 <> 0) (deadlineInMs 60000L<ms>) then
                    // A reply of 3 acknowledges the request without an answer.
                    match msgReadI32 msg 20 with
                    | 1 -> 1
                    | 2 -> 2
                    | _ -> 0
                else 0
            msgRelease msg
            status

let triggerLinux ring op (id: string) (label: string) (accent: uint32) =
    op >= 2 && op <= 6 && requestLinux ring op id label accent = 1

// Observe one identity: op 7 is component, 8 ephemeral. None means the
// state is unknown, never that the worker is stopped.
let queryLinux ring op (id: string) (label: string) (accent: uint32) : bool option =
    if op <> 7 && op <> 8 then None
    else
        match requestLinux ring op id label accent with
        | 1 -> Some true
        | 2 -> Some false
        | _ -> None

let private linuxNumber kind =
    match kind with SystemLinux -> 0 | ComponentLinux -> 1 | EphemeralLinux -> 2

type private Running =
    { Profile: HvManager.LinuxSpec
      Instance: HvManager.Instance
      Lease: HvDiskLease option }

// The System installation alone receives the pre-wired services, console
// input and network. Disk 2 is a separate component grant and must never
// be reassigned to another identity. Ephemeral workers get a new RAM disk.
let private serveLinux (plan: Plan) (disks: HvBootDisks option) =
    let live = Array.create<Running option> 3 None
    // An empty slot is not proof of retirement. Once cleanup is unconfirmed,
    // refuse the slot until reboot: an orphan may still own its backing.
    let quarantined = Array.create 3 false
    let mutable systemConsumed = false
    let quarantine index =
        quarantined.[index] <- true
        putS "[HV] Linux slot quarantined "; putd index; nl ()
    let stop index =
        match live.[index] with
        | None -> not quarantined.[index]
        | Some worker ->
            live.[index] <- None
            let retired = HvManager.stopInstance worker.Instance
            let closed = match worker.Lease with Some lease -> hvDiskClose lease | None -> true
            if not (retired && closed) then quarantine index
            retired && closed
    let launch (storage: HvBootDisks) (profile: HvManager.LinuxSpec) =
        let index = linuxNumber profile.Kind
        let system = index = 0
        let disk = if system then storage.First elif index = 1 then storage.Second else None
        let lease = Option.bind hvDiskOpen disk
        if disk.IsSome && lease.IsNone then
            // A failed open does not report whether its provider retired.
            quarantine index
            false
        else
            let boot = if system then plan.Boot else hvLinuxSibling plan.Boot profile.Kind
            let device = plan.Devices.[0]
            let machine: HvManager.Machine =
                { Number = index; Linux = profile; Placement = placement boot index
                  Disk = Option.map hvDiskForChild lease
                  Network = if system then device.Network else ndNoPort
                  Graphics = if system then device.Graphics else gpuNoPort
                  Agent = if system then Option.map (fun g -> g, None) device.Agent else None }
            if system then systemConsumed <- ndPortValid device.Network || gpuPortAvailable device.Graphics
            match HvManager.startInstance boot machine with
            | None ->
                // Nor does a failed start confirm that its worker retired.
                Option.iter (fun d -> hvDiskClose d |> ignore) lease
                quarantine index
                false
            | Some instance ->
                live.[index] <- Some { Profile = profile; Instance = instance; Lease = lease }
                true
    let command start (profile: HvManager.LinuxSpec) =
        let index = linuxNumber profile.Kind
        match live.[index] with
        | Some active when active.Profile.Id <> profile.Id -> false
        | Some active when start ->
            active.Profile.Marking.Label = profile.Marking.Label &&
            active.Profile.Marking.AccentRgb = profile.Marking.AccentRgb
        | _ when not start -> stop index
        | _ when quarantined.[index] -> false
        | _ when index = 0 && systemConsumed -> false
        | _ ->
            match disks with
            | Some storage when index = 1 && (storage.Second.IsNone || plan.Boot.ComponentId <> profile.Id) ->
                putS "[HV] no persistent disk grant for component "; putS profile.Id; nl ()
                false
            | Some storage -> launch storage profile
            | None -> false
    // Stop is a separate, acknowledged request. Never stop a worker here.
    let rollback (profile: HvManager.LinuxSpec) =
        let index = linuxNumber ComponentLinux
        if live.[index].IsSome || quarantined.[index] || plan.Boot.ComponentId <> profile.Id then false
        else
            match disks with
            | Some { Second = Some grant } -> hvDiskRollback grant
            | _ -> false
    // Read-only. Another identity in the slot looks the same as an empty
    // one. An exited worker is not running even before the loop reaps it.
    let query (profile: HvManager.LinuxSpec) =
        let index = linuxNumber profile.Kind
        if quarantined.[index] then 3
        else
            match live.[index] with
            | Some active when active.Profile.Id = profile.Id &&
                               not (evtReady (HvManager.instanceExit active.Instance)) -> 1
            | _ -> 2
    let request msg =
        let op = msgReadI32 msg 0
        let accent = uint32 (msgReadI32 msg 4)
        let n = msgReadI32 msg 8
        let m = msgReadI32 msg 12
        let p = msgPayloadK msg
        let text off count = System.String(Array.init count (fun i -> char (kRd8 p ((off + i) * 1<bytes>))))
        let profile kind = HvManager.linuxSpec kind (text 24 n) (text (24 + n) m) accent
        let result ok = if ok then 1 else 2
        let status =
            match op with
            | 2 | 4 -> result (command (op = 2) (profile ComponentLinux))
            | 3 | 5 -> result (command (op = 3) (profile EphemeralLinux))
            | 6 -> result (rollback (profile ComponentLinux))
            | 7 -> query (profile ComponentLinux)
            | 8 -> query (profile EphemeralLinux)
            | _ -> 2
        msgWriteI32 msg 20 status
        ringSignal (msgReadI32 msg 16)
        msgRelease msg
    if disks.IsSome then putS "[HV] Linux launch service ready\n"
    else putS "[HV] Linux storage unavailable; refusing launches\n"
    let mutable serving = true
    while serving do
        let mutable next = Recv plan.TriggerRing
        for i = 0 to live.Length - 1 do
            match live.[i] with
            | Some worker -> next <- Choose(Wrap(HvManager.instanceExit worker.Instance, fun _ -> 10 + i), next)
            | None -> ()
        let event = syncUntil next deadlineNever
        if event = 1 then
            if not (command true (HvManager.defaultLinux plan.Boot)) then putS "[HV] System Linux launch failed\n"
        elif event >= 10 && event < 13 then stop (event - 10) |> ignore
        elif event < RING_CLOSED then request (hvRingUnpack event)
        else serving <- false
    for i = 0 to live.Length - 1 do stop i |> ignore

let private compose (plan: Plan) =
    let boot = plan.Boot
    if hvTakeBootMedia boot.Media then
        match hvDiskResolveBoot plan.Labels plan.Scan with
        | disks when plan.TriggerRing <> 0 -> serveLinux { plan with Boot = { boot with LinuxSession = true } } disks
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
                let run = if plan.DesktopSession then desktopOnce else single
                match backing with
                | None -> run plan None
                | Some partition ->
                    match hvDiskOpen partition with
                    | None -> putS "[HV] scoped disk provider startup failed\n"
                    | Some lease ->
                        run plan (Some lease)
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
    | Installed of HvBootDisks
    | Unavailable

type private LaunchSlot = {
    mutable Current: ProcIdentity
    mutable Cancel: EndpointCtl
}

type Linux = private {
    Boot: HvBootInput
    Network: NdPort[]
    mutable Provision: Provision
    mutable Next: int
    Slots: LaunchSlot[]
    // An installation with Boot.HomeAppliance is reached only through homeAppliance.
    mutable ApplianceUsed: bool
}

// hvBoot already refused every other option. Check the assembled grants too:
// exactly one disk label, no network, and one boot without display or agent.
// An accelerated appliance may have no disk (-1), but never a malformed label (-2).
let private applianceInstall (boot: HvBootInput) (first, second, cowBase) (network: NdPort[]) =
    boot.LinuxKind = ComponentLinux && hvLinuxTransport boot && boot.MaxBoots = 1 && boot.Repeats = 1 &&
    boot.GpuMode = 0 && not boot.Agent && not boot.LinuxX11 && not boot.RingProbe && not boot.ConsoleSync &&
    hvBootInputSize boot.Media = 0<bytes> && not (hvHasTestPayload boot.Media) &&
    (first > 0 || (boot.Virgl && first = -1)) && second = -1 && cowBase = -1 &&
    (network.Length = 0 || fwcfgFind "opt/fsc/hv/egress-any" <> 0)

/// Owns the boot's media and any worker port from here on, even if it refuses them.
let linux (input: HvBootInput option) labels scan network =
    match input with
    | Some boot when boot.Mode = 2 && boot.Managed = 0 && (boot.GpuMode > 0 || boot.VenusGpu || hvLinuxTransport boot) &&
                     boot.Sound = 0 && boot.FbMode = 0 && not boot.EduProbe && not boot.PauseTest &&
                     hvVirglAdmits boot && (not boot.HomeAppliance || applianceInstall boot labels network) ->
        Some { Boot = { boot with LinuxSession = true }; Network = network; Provision = Pending (labels, scan); Next = 0
               ApplianceUsed = false
               Slots = Array.init 3 (fun _ -> { Current = 0L<procidentity>; Cancel = 0L<endpointctl> }) }
    | _ ->
        Option.iter (fun (boot: HvBootInput) ->
            hvCloseVirgl boot
            hvReleaseBootMedia boot.Media) input
        hvDiskReleaseLabels labels
        if int64 scan <> 0L then endpointCloseRecv scan |> ignore
        for port in network do ndClosePort port
        putS "[LINUX] unsupported installation\n"
        None

let private moveLinux installation child =
    match installation with
    | Some spec ->
        match spec.Provision with
        | Pending (labels, scan) ->
            let rx = if int64 scan = 0L then scan else endpointMoveRecv scan child false
            let ports = Array.map (fun port -> ndMovePort port child true) spec.Network
            if (int64 scan <> 0L && int64 rx = 0L) || Array.exists (fun p -> not (ndPortValid p)) ports then None
            else
                // Share the media last: no earlier failure then has a share to reclaim.
                let struct (moved, boot) = hvMoveVirgl spec.Boot child
                if not moved || not (hvShareBootMedia spec.Boot.Media child) then None
                else
                    spec.Provision <- Delegated (labels, child)
                    Some { spec with Boot = boot; Network = ports; Provision = Pending (labels, rx) }
        | _ -> None
    | None -> None

/// Move an installation to an unpublished child. Linux is optional: after None the child
/// may still start, without it, and closeLinux here releases the rest. Call this in the
/// process that made the worker port. On failure the port may already belong to the child,
/// where DirectVirgl.close here does nothing; only the maker's revoke still ends the session.
let bindLinux installation child : Linux option =
    match moveLinux installation child, installation with
    | None, Some spec ->
        Option.iter DirectVirgl.revoke spec.Boot.VirglWorker
        None
    | bound, _ -> bound

let takeLinux installation =
    match installation with
    | Some (spec: Linux) ->
        match spec.Provision with
        | Pending (((first, _, _) as labels), scan) ->
            if not (hvTakeBootMedia spec.Boot.Media) then failwith "Linux media grant"
            spec.Provision <-
                match hvDiskResolveBoot labels scan with
                | Some disks when (disks.Second.IsNone || spec.Boot.LinuxKind = SystemLinux) &&
                                    (not spec.Boot.HomeAppliance || disks.First.IsSome ||
                                     (spec.Boot.Virgl && first = -1)) -> Installed disks
                | _ ->
                    hvCloseVirgl spec.Boot
                    putS "[LINUX] disk grant rejected\n"
                    Unavailable
        | _ -> ()
    | None -> ()

// Never true of an appliance, so launchLinux refuses it as well.
let linuxAvailable installation kind =
    match installation with
    | Some (spec: Linux) when spec.Boot.HomeAppliance -> false
    | Some spec ->
        match spec.Provision with
        | Installed disks ->
            kind = spec.Boot.LinuxKind ||
            (spec.Boot.LinuxKind = SystemLinux && hvLinuxTransport spec.Boot &&
             (kind = EphemeralLinux || (kind = ComponentLinux && disks.Second.IsSome)))
        | _ -> false
    | None -> false

let linuxUsesGpu installation =
    match installation with
    | Some (spec: Linux) -> spec.Boot.GpuMode > 0 || spec.Boot.VenusGpu
    | None -> false

/// The host-named ComponentId of a primary component explicitly opted in to the
/// scoped exchange. None for every other installation, and never for a sibling.
let componentExchange installation : string option =
    match installation with
    | Some (spec: Linux) when spec.Boot.ComponentExchange && spec.Boot.LinuxKind = ComponentLinux ->
        Some spec.Boot.ComponentId
    | _ -> None

let linuxMarking installation kind =
    match installation with
    | Some (spec: Linux) -> (HvManager.defaultLinux { spec.Boot with LinuxKind = kind }).Marking
    | None -> failwith "missing Linux installation"

let private cancelLinux spec =
    if int64 spec.Cancel <> 0L then
        endpointRevoke spec.Cancel |> ignore
        spec.Cancel <- 0L<endpointctl>

let stopLinux installation kind =
    match installation with
    | Some spec -> cancelLinux spec.Slots.[linuxNumber kind]
    | None -> ()

let closeLinux installation =
    match installation with
    | Some spec ->
        for slot in spec.Slots do cancelLinux slot
        // Closes only a worker port that was never handed on.
        hvCloseVirgl spec.Boot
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

// The System Linux fixture's one explicitly delegated document. There is no
// clipboard role here: clipboard text moves only through a Paste client.
type private Document = {
    Target: CapRpc.Value
    Read: int
    Write: int
}

let private documentSlot = 2

let private bindDocument environment =
    match CapRpc.byName environment "resolve" (CapRpc.Text "document") with
    | CapRpc.Remote _ as target ->
        match CapRpc.lookup target "read", CapRpc.lookup target "write" with
        | Some rd, Some wr when rd.Input = CapRpc.wordKind && rd.Output = CapRpc.bytesKind &&
                                wr.Input = CapRpc.bytesKind && wr.Output = CapRpc.wordKind ->
            Some { Target = target; Read = rd.Id; Write = wr.Id }
        | _ ->
            CapRpc.release target |> ignore
            None
    | _ -> None

// The launch supervisor alone resolves the optional document. No guest
// data is interpreted as a service name, a path, an RPC method or a handle.
let private exchange (peer: VmLink) (b: Document) =
    let report direction n =
        putcLineAcquire ()
        putS "[LINUX] document"; putS direction; putd n; nl ()
        putcLineRelease ()
    if peer.Connected then
        match CapRpc.invoke b.Target b.Read (CapRpc.Word 0L) with
        | CapRpc.Bytes bytes ->
            let n = bufFrozenLength bytes
            let allowed = n > 0 && n <= int hvExchangeLimit
            let sent = allowed && bufFrozenSend4 peer.Requests (int hvExchangeSync) documentSlot bytes 0
            bufFrozenRelease bytes
            if sent then
                let result = syncUntil (endpointRecvEvent peer.Replies) (deadlineInMs 6000L<ms>)
                if result = hvExchangeImported then report " to Linux bytes=" n
                elif result = hvExchangeConfirmed then report " verified bytes=" n
                elif result = hvExchangeChanged then
                    let struct (ok, slot, handle, _) = endpointTryRead3 peer.Replies
                    let data = if ok = 1 then bufFrozenReceive peer.Replies handle else noFrozenBuf
                    let size = bufFrozenLength data
                    if slot = documentSlot && size > 0 && size <= int hvExchangeLimit then
                        match CapRpc.invoke b.Target b.Write (CapRpc.Bytes data) with
                        | CapRpc.Word count when count = int64 size -> report " from Linux bytes=" size
                        | _ -> report " refused bytes=" size
                    else vmLinkClose peer
                    bufFrozenRelease data
                elif result <> hvExchangeSame && result <> vmBadState && result <> vmDenied then
                    vmLinkClose peer
            elif allowed then vmLinkClose peer
        | _ -> ()

// The only launch whose supervisor may hold clipboard authority. An exchange
// boot without an agent delegates its lane to the portal in HvManager instead.
let private pasteRoute (boot: HvBootInput) =
    boot.ComponentExchange && boot.Agent && boot.LinuxKind = ComponentLinux && boot.LinuxX11 && boot.Managed = 0

// Wait for the trusted chooser. HvManager is not watching its events during
// this callback, so watch cancellation here, but leave the word for it.
let private choosePaste (peer: VmLink) (client: Paste.Client) cancel : byte[] option =
    match Paste.request client with
    | None -> None
    | Some ticket ->
        let limit = deadlineInMs 25000L<ms>
        let gone = Choose (EndpointReadable cancel, ReceiverClosed peer.Requests)
        let mutable chosen = None
        let mutable waiting = true
        while waiting do
            match Paste.poll ticket with
            | Paste.Delivered bytes ->
                chosen <- Some bytes
                waiting <- false
            | Paste.Cancelled -> waiting <- false
            | Paste.Pending ->
                let ended = syncUntil gone (deadlineEarliest (deadlineInMs 20L<ms>) limit) <> NOT_READY
                if ended then vmLinkClose peer
                if ended || deadlinePassed limit then
                    Paste.cancel ticket
                    waiting <- false
        chosen

// Answer one request with exactly the chosen text, or with no data.
let private deliverPaste (peer: VmLink) token (chosen: byte[] option) =
    let data =
        match chosen with
        | Some bytes when bytes.Length <= int hvExchangeLimit && Paste.validText bytes -> CapRpc.freezeBytes bytes
        | _ -> noFrozenBuf
    let sent =
        if data = noFrozenBuf then endpointTrySend4 peer.Requests (int hvPasteDeliver) token 0 0 = 1
        else bufFrozenSend4 peer.Requests (int hvPasteDeliver) token data 0
    bufFrozenRelease data
    let result = if sent then syncUntil (endpointRecvEvent peer.Replies) (deadlineInMs 6000L<ms>) else NOT_READY
    if result <> hvExchangeImported && result <> vmDenied then vmLinkClose peer

// HvManager consumed hvExchangeReady; the rest of its frame is kind, handle
// and token. Contents are never logged, kept or compared with an older copy.
let private pasteEvent (peer: VmLink) (client: Paste.Client) cancel =
    let struct (status, kind, handle, token) = endpointTryRead3 peer.Replies
    if status = 1 && (kind = 1 || kind = 2) && token > 0 then
        let data = bufFrozenReceive peer.Replies handle
        let size = bufFrozenLength data
        let text = if size > 0 && size <= int hvExchangeLimit then CapRpc.frozenToBytes data else None
        bufFrozenRelease data
        match text with
        | Some bytes -> Paste.offer client (kind = 2) bytes |> ignore
        | None -> vmLinkClose peer
    elif status = 1 && kind = 3 && handle = 0 && token > 0 then
        let chosen = choosePaste peer client cancel
        if peer.Connected then deliverPaste peer token chosen
    else vmLinkClose peer

let private desktop (boot: HvBootInput, disk, network, display, environment, cancel, documents: CapRpc.Worker option) =
    bufCapStrict ()
    // Other routes keep their port whole: a portal may still need its lane.
    let struct (graphics, lane) = if pasteRoute boot then gpuSplitPaste display else struct (display, None)
    let paste = Option.map PasteWire.connect lane
    let start lease =
        let document =
            match environment with
            | Some env when boot.Agent && boot.LinuxKind = SystemLinux -> bindDocument env
            | _ -> None
        let run agent tick =
            let machine: HvManager.Machine =
                let number = linuxNumber boot.LinuxKind
                { Number = number; Linux = HvManager.defaultLinux boot
                  Placement = placement boot number; Disk = Option.map hvDiskForChild lease
                  Network = network; Graphics = graphics; Agent = agent }
            HvManager.desktop boot machine cancel tick documents
        let ok =
            if not boot.Agent then run None None
            else
                let struct (peer, server) = vmLinkOpen ()
                let changes =
                    match paste, document with
                    | Some client, _ -> Some (peer, fun () -> pasteEvent peer client cancel)
                    | None, Some b -> Some (peer, fun () -> exchange peer b)
                    | None, None -> None
                let ok = peer.Connected && run (Some (HvAgentDesktop paste.IsSome, Some server)) changes
                vmLinkClose peer
                ok
        Option.iter (fun (b: Document) -> CapRpc.release b.Target |> ignore) document
        ok
    // An accelerated boot verifies host VirGL readiness before opening the disk.
    let renderReady () =
        not boot.Virgl ||
        (match boot.VirglWorker with
         | Some port -> DirectVirgl.awaitServingOrCancel port cancel
         | None -> false)
    let ok =
        if not (hvTakeBootMedia boot.Media) then false
        else
            let result =
                match disk with
                | _ when not (renderReady ()) ->
                    putS "[LINUX] render worker unavailable or cancelled\n"
                    false
                // An opted-in agent boot off pasteRoute, or without its Paste grant.
                // Without an agent, HvManager checks the lane still in the port.
                | _ when boot.ComponentExchange && boot.Agent && paste.IsNone -> false
                | None -> start None
                | Some grant ->
                    match hvDiskOpen grant with
                    | None -> false
                    | Some lease ->
                        let clean = start (Some lease)
                        hvDiskClose lease && clean
            hvReleaseBootMedia boot.Media
            result
    // Closes only what never reached the machine.
    if boot.Virgl then
        hvCloseVirgl boot
        gpuClosePort graphics
    Option.iter Paste.close paste
    Option.iter (fun route -> CapRpc.release route |> ignore) environment
    putS (if ok then "[LINUX] retired\n" else "[LINUX] launch or retirement failed\n")

// Shared by launchLinux and homeAppliance, which decide whether to launch and with
// which boot value: spec.Boot, or one derived from it that shares its media. The
// caller still owns client and environment if this returns zero. It always keeps
// teardown authority over documents; only the client route moves. A worker port in
// boot is used up either way.
let private spawnLinux (spec: Linux) (slot: LaunchSlot) (disks: HvBootDisks) (boot: HvBootInput) client environment
                       (documents: CapRpc.Worker option) =
    cancelLinux slot
    let kind = boot.LinuxKind
    let primary = kind = spec.Boot.LinuxKind
    let disk =
        if kind = EphemeralLinux then None
        elif primary then disks.First
        else disks.Second
    let networked = primary && spec.Network.Length <> 0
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
            if not networked then ndNoPort
            else
                let port = ndMovePort spec.Network.[spec.Next] child true
                spec.Next <- spec.Next + 1
                port
        let route = Option.bind (fun w -> CapRpc.tryWireClient w child true) documents
        let struct (moved, sent) = hvMoveVirgl boot child
        // An exchange component without a GPU still gets one mapped Wayland window,
        // and so does an accelerated appliance with a disk.
        let displayed = boot.GpuMode > 0 || boot.VenusGpu || boot.ComponentExchange || (boot.Virgl && Option.isSome disk)
        // Share the media last: every earlier failure then has no share to reclaim.
        if gpuPortAvailable display <> displayed || int64 rx = 0L || not moved ||
           env.IsSome <> environment.IsSome || route.IsSome <> documents.IsSome ||
           (networked && not (ndPortValid net)) || not (hvShareBootMedia boot.Media child) then None
        else
            shared <- child
            Some (sent, disk, net, display, env, rx, route)
    let id =
        if int64 ctl = 0L then 0L<procidentity>
        else spawnWithEndpointWiring "linux" 0 (heapSize 1048576L<bytes>) 131072L<bytes> wire desktop
    slot.Cancel <- ctl
    slot.Current <- id
    if int64 id = 0L then
        if int64 shared <> 0L then hvReclaimBootMedia boot.Media shared
        hvCloseVirgl boot
        cancelLinux slot
    id

// One active launch per role. Network registrations are one-use and are
// not inherited by siblings spawned from a System installation. Documents go
// only to an opted-in primary component; the caller still stops their worker.
let launchLinux installation kind client environment (documents: CapRpc.Worker option) =
    let id =
        match installation with
        | Some spec when linuxAvailable installation kind && (kind = SystemLinux || Option.isNone environment) &&
                         (Option.isNone documents ||
                          (kind = ComponentLinux && spec.Boot.LinuxKind = ComponentLinux && spec.Boot.ComponentExchange)) ->
            let slot = spec.Slots.[linuxNumber kind]
            match spec.Provision with
            | Installed disks when (int64 slot.Current = 0L || rtProcRetired slot.Current) &&
                                   (kind <> spec.Boot.LinuxKind || spec.Network.Length = 0 || spec.Next < spec.Network.Length) ->
                let boot: HvBootInput =
                    if kind = spec.Boot.LinuxKind then spec.Boot
                    else { hvLinuxSibling spec.Boot kind with GpuMode = spec.Boot.GpuMode }
                spawnLinux spec slot disks boot client environment documents
            | _ -> 0L<procidentity>
        | _ -> 0L<procidentity>
    if int64 id = 0L then
        gpuClosePort client
        Option.iter (fun route -> CapRpc.release route |> ignore) environment
        putS "[LINUX] launch denied\n"
    id

/// All that the root Home gets of an appliance: which component it is, and one
/// start. stopLinux and closeLinux cancel it like any other launch.
type HomeAppliance =
    { ApplianceId: string
      /// It has its own render worker.
      Accelerated: bool
      /// False only for an accelerated appliance that shows nothing.
      HasDisk: bool
      /// Takes the PresentationId, which only selects what is displayed, and the
      /// graphics port of the appliance's one window. The presentation is empty
      /// exactly without a disk. The port has no clipboard lane, and is gpuNoPort
      /// unless Accelerated and HasDisk. Zero if it did not start. Arguments of
      /// another shape are refused and do not count as the start; otherwise every
      /// call after the first returns zero. On zero the caller still owns the port and
      /// must close it; otherwise the port has moved to the new process.
      StartOnce: string -> GpuPort -> ProcIdentity }

/// Call after takeLinux. None unless this process holds a clean appliance
/// installation: its sole disk resolved, or none requested by an accelerated one,
/// no network, and never started.
let homeAppliance (installation: Linux option) : HomeAppliance option =
    match installation with
    | Some spec when spec.Boot.HomeAppliance && not spec.ApplianceUsed &&
                     (spec.Network.Length = 0 || fwcfgFind "opt/fsc/hv/egress-any" <> 0) &&
                     hvVirglAdmits spec.Boot ->
        match spec.Provision with
        | Installed disks when (disks.First.IsSome || spec.Boot.Virgl) && disks.Second.IsNone ->
            let accelerated = spec.Boot.Virgl
            let hasDisk = disks.First.IsSome
            let start (presentation: string) (port: GpuPort) : ProcIdentity =
                let struct (window, paste) = gpuSplitPaste port
                let shaped = (presentation.Length <> 0) = hasDisk && Option.isNone paste &&
                             gpuPortAvailable window = (accelerated && hasDisk)
                // Never closes port on zero: the caller does.
                if not shaped || spec.ApplianceUsed then 0L<procidentity>
                else
                    // Used even if the spawn fails: the disk is disposable, and a
                    // failure does not prove that it is still pristine.
                    spec.ApplianceUsed <- true
                    match spec.Provision with
                    // closeLinux may have withdrawn it since.
                    | Installed _ ->
                        // applianceInstall made ComponentLinux the kind of spec.Boot.
                        let boot: HvBootInput = { spec.Boot with PresentationId = presentation }
                        spawnLinux spec spec.Slots.[linuxNumber ComponentLinux] disks boot window None None
                    | _ -> 0L<procidentity>
            Some { ApplianceId = spec.Boot.ComponentId; Accelerated = accelerated; HasDisk = hasDisk; StartOnce = start }
        | _ -> None
    | _ -> None

/// Give up an appliance that Home will not offer: it can no longer start, and its unused
/// worker closes now. The media stays with closeLinux. Does nothing to one already
/// started, or to any other installation.
let refuseAppliance (installation: Linux option) : unit =
    match installation with
    | Some spec when spec.Boot.HomeAppliance && not spec.ApplianceUsed ->
        spec.ApplianceUsed <- true
        hvCloseVirgl spec.Boot
    | _ -> ()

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

let launchWithTrigger desktopHome (triggerRing: int) (input: HvBootInput option) labels rollback scan ready (network: NdPort[]) graphics0 graphics1 record edu operator sound =
    let identity =
        match input with
        | None -> 0L<procidentity>
        // Only homeAppliance starts an accelerated guest.
        | Some boot when boot.Virgl || Option.isSome boot.VirglWorker ->
            putS "[HV] accelerated launch denied\n"
            hvCloseVirgl boot
            hvReleaseBootMedia boot.Media
            0L<procidentity>
        | Some boot when boot.Sound <> 0 && Option.isNone sound ->
            putS "[HV] requested sound grant unavailable\n"
            hvReleaseBootMedia boot.Media
            0L<procidentity>
        | Some boot ->
            let display = boot.GpuMode > 0 || boot.VenusGpu || boot.FbMode > 0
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
                               Operator = operator; Sound = audio; TriggerRing = triggerRing
                               DesktopSession = desktopHome && boot.LinuxSession && boot.LinuxKind <> SystemLinux &&
                                                hvLinuxTransport boot && boot.Repeats = 1 && boot.FbMode = 0 &&
                                                not boot.RingProbe && edu.IsNone && audio.IsNone }
                    | _ -> None
            let id = spawnWithEndpointWiring "hv-compose" 0 (heapSize 524288L<bytes>) 0L<bytes> wire compose
            if id = 0L<procidentity> && shared <> 0L<procidentity> then hvReclaimBootMedia boot.Media shared
            hvReleaseBootMedia boot.Media
            putS "[HV] opt/fsc/hv mode="; putd boot.Mode; putS " launch pid="; putd (int (procIdentityPid id)); nl ()
            id
    if identity = 0L<procidentity> then hvDiskReleaseLabels labels
    identity <> 0L<procidentity>

