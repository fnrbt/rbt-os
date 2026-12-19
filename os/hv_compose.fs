module HvCompose

// Only the boot composer sees the storage catalog or both sets of ports.
// The manager and each worker receive roots with their own subset already
// transferred; neither can use a selector to find additional host services.
type private Devices = { Network: NdPort; Graphics: GpuPort; Agent: HvAgentGrant option }
type private Plan =
    { Boot: HvBootInput; Devices: Devices[]
      Labels: int * int * int; Rollback: bool; Scan: RecvEndpoint; Ready: AcpiReady option
      Record: int; Edu: EduGrant option; Operator: Ring3Gate option; Sound: HvSoundPort option }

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

let private placement count offset =
    let cpus = Array.zeroCreate<int> count
    // Keep CPU 0 available for device processes when there are spare cores.
    let baseCpu = if count < rtOnlineCpus then 1 else 0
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

let private singleProc (boot: HvBootInput, cpus, disk, record, devices: Devices[], edu, sound) =
    if hvTakeBootMedia boot.Media then
        let display = if hvHwVendor () <> HV_NONE then hvFbOpen devices.[0].Graphics boot.FbMode else None
        let mutable i = 0
        while i < boot.Repeats do
            let ports = devices.[i]
            let agent = Option.map (fun grant -> grant, None) ports.Agent
            if hvVmmProc boot cpus disk record ports.Network ports.Graphics display edu sound None agent then i <- i + 1
            else i <- boot.Repeats
        hvFbClose display
        hvReleaseBootMedia boot.Media

let private single (plan: Plan) (lease: HvDiskLease option) =
    let boot = plan.Boot
    let cpus = placement boot.CpuCount 0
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
    let id = spawnWithEndpointWiring "hv-vmm" 0 (heapSize 1048576L<bytes>) 0L<bytes> wire singleProc
    if id = 0L<procidentity> then
        if shared <> 0L<procidentity> then hvReclaimBootMedia boot.Media shared
        putS "[HV] scoped VMM spawn failed\n"
    else
        while not (rtProcRetired id) do syncUntil Never (deadlineInMs 10L<ms>) |> ignore

let private managed (plan: Plan) first second =
    let boot = plan.Boot
    let machine id provider (ports: Devices) : HvManager.Machine =
        { Number = id; Placement = placement boot.CpuCount id; Disk = hvDiskForChild provider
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

let launch (input: HvBootInput option) labels rollback scan ready (network: NdPort[]) graphics0 graphics1 record edu operator sound =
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
                  Agent = if boot.Agent then Some (agentGrant i) else None })
            let missing (device: Devices) =
                (display && not (gpuPortAvailable device.Graphics)) ||
                (network.Length <> 0 && not (ndPortValid device.Network))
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
                               Operator = operator; Sound = audio }
                    | _ -> None
            let id = spawnWithEndpointWiring "hv-compose" 0 (heapSize 524288L<bytes>) 0L<bytes> wire compose
            if id = 0L<procidentity> && shared <> 0L<procidentity> then hvReclaimBootMedia boot.Media shared
            hvReleaseBootMedia boot.Media
            putS "[HV] opt/fsc/hv mode="; putd boot.Mode; putS " launch pid="; putd (int (procIdentityPid id)); nl ()
            id
    if identity = 0L<procidentity> then hvDiskReleaseLabels labels
    identity <> 0L<procidentity>
