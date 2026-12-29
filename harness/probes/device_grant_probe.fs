/// Hands the assigned EDU device to a ring-3 driver and then to a VM. Each must
/// complete the whole DeviceDriver script, and must lose the device when it ends.
/// Any failure withdraws the device and panics.
module DeviceGrantProbe

let private processPages = 128
// EnvProcess.start spends one child slot on its own page reservation before any
// driver code runs, and refuses to start without one. None is left over.
let private processChildren = 1

let private guestMiB = 512
let private guestPages = 163840    // guest RAM plus 128 MiB for the VMM
let private hostCpu = 0

let private invalidOpcode = 6      // the driver's deliberate #UD after success
let private bootstrapLane = 1
let private framesPerTurn = 16     // bounds the work a hostile guest can cause

type private Guest =
    { mutable Ready: bool
      mutable CleanExit: bool
      mutable Failure: string }

let private stop (message: string) : 'a =
    kernelPanic message
    failwith message

let private abandon (binding: DevicePort.Binding) (message: string) : 'a =
    DevicePort.withdraw binding
    putS "[ENV-EDU] replies="; putd (DevicePort.replies binding)
    putS " expected="; putd DeviceDriver.count; nl ()
    stop message

let private denied (lease: DeviceGrant.Lease) (request: Device.Message) : bool =
    match DeviceGrant.dispatch lease request with
    | Device.Message.Result (status, _) -> status < 0
    | _ -> false

/// A retired lease must refuse reads, writes and DMA.
let private requireStale (lease: DeviceGrant.Lease) (stage: string) : unit =
    let read : bool = denied lease (Device.Message.Read32 0)
    let write : bool = denied lease (Device.Message.Write32 (4, 123))
    let transfer : bool = denied lease (Device.Message.Transfer (0, 4))
    if not (read && write && transfer) then
        putS "[ENV-EDU] stale lease accepted: "; putS stage; nl ()
        stop "ENV-EDU: stale lease"

let private bind (broker: DeviceGrant.Broker) (stage: string) : DevicePort.Binding =
    match DevicePort.bind broker with
    | Some (binding: DevicePort.Binding) -> binding
    | None ->
        putS "[ENV-EDU] bind failed: "; putS stage; nl ()
        stop "ENV-EDU: device port"

/// A fresh parent with a slot for one derived root, which holds exactly this port.
let private scope (binding: DevicePort.Binding) (pages: int) (children: int) : struct (Launch.Root * Launch.Root) =
    let outer : Launch.Budget = { Pages = pages; Threads = 1; Children = children + 1 }
    let inner : Launch.Budget = { Pages = pages; Threads = 1; Children = children }
    match Launch.root outer [| DevicePort.port binding |] with
    | None -> abandon binding "ENV-EDU: parent root"
    | Some (parent: Launch.Root) ->
        match Launch.derive parent inner [| DevicePort.role |] with
        | None ->
            Launch.revoke parent
            abandon binding "ENV-EDU: derived root"
        | Some (child: Launch.Root) -> struct (parent, child)

/// The environment is gone, and retiring its root must already have closed the
/// port: EnvProcess revokes the ring-3 root, converse revokes the VM's. Launch's
/// callback cannot wait for the hardware, so drain it here. The environment must
/// also have made every request.
let private requireFinished (binding: DevicePort.Binding) : unit =
    if DevicePort.active binding then abandon binding "ENV-EDU: device outlived its environment"
    DevicePort.withdraw binding
    if not (DevicePort.retired binding) then abandon binding "ENV-EDU: device not retired"
    if DevicePort.replies binding <> DeviceDriver.count then abandon binding "ENV-EDU: reply count"

// ---- ring 3 ------------------------------------------------------------------

let private runProcess (gate: Ring3Gate) (broker: DeviceGrant.Broker) : DeviceGrant.Lease =
    let binding : DevicePort.Binding = bind broker "ring3"
    if (DevicePort.bind broker).IsSome || (DeviceGrant.acquire broker).IsSome then
        abandon binding "ENV-EDU: device leased twice"
    let struct (parent, root) = scope binding processPages processChildren
    match EnvProcess.start gate root (DeviceDriver.image ()) [| DevicePort.role |] noFrozenBuf with
    | None -> abandon binding "ENV-EDU: ring3 start"
    | Some (child: EnvProcess.Child) ->
        let deadline : Deadline = deadlineInMs 10000L<ms>
        let mutable live = true
        while live do
            live <- EnvProcess.step child
            if live then
                match DevicePort.pump binding with
                | DevicePort.Pump.Faulted -> abandon binding "ENV-EDU: ring3 protocol"
                | _ -> ()
                if deadlinePassed deadline then abandon binding "ENV-EDU: ring3 deadline"
                procCheckpoint () |> ignore
        let fault : int = EnvProcess.fault child
        if fault <> invalidOpcode then
            putS "[ENV-EDU] ring3 fault="; putd fault; nl ()
            abandon binding "ENV-EDU: ring3 fault"
        requireFinished binding
        Launch.revoke parent
        let lease : DeviceGrant.Lease = DevicePort.lease binding
        requireStale lease "ring3 exit"
        lease

// ---- VM ----------------------------------------------------------------------

let private readAcknowledgement (guest: Guest) (frame: Wire.Frame) : unit =
    match Environment.BootstrapCodec.tryDecode frame with
    | Some Environment.Bootstrap.Ready when not guest.Ready -> guest.Ready <- true
    | Some _ ->
        // A second Ready, or a grant or withdrawal this guest must not send.
        WireIpc.discard frame
        guest.Failure <- "ENV-EDU: vm acknowledgement"
    | None ->
        WireIpc.discard frame
        guest.Failure <- "ENV-EDU: vm malformed acknowledgement"

// One turn of the VMM loop. False aborts the guest, and vmRunNative then reports
// failure. So keep returning true after Ready, until the guest powers itself off.
let private guestStep (binding: DevicePort.Binding) (guest: Guest) (deadline: Deadline) (link: HvLink.Link) : bool =
    match DevicePort.pump binding with
    | DevicePort.Pump.Faulted -> guest.Failure <- "ENV-EDU: vm protocol"
    | _ -> ()
    let mutable left = framesPerTurn
    while left > 0 && guest.Failure = "" do
        match HvLink.tryRecv link bootstrapLane with
        | None -> left <- 0
        | Some (frame: Wire.Frame) ->
            readAcknowledgement guest frame
            left <- left - 1
    if guest.Failure = "" && deadlinePassed deadline then guest.Failure <- "ENV-EDU: vm deadline"
    guest.Failure = ""

let private converse (binding: DevicePort.Binding) (boot: HvBootInput) : unit =
    let struct (parent, root) = scope binding guestPages 0
    let guest : Guest = { Ready = false; CleanExit = false; Failure = "" }
    let deadline : Deadline = deadlineInMs 60000L<ms>
    // vmRunNative returns true only once the VM and its hardware have retired. It
    // leaves the root active, so Launch.launch must return this instance.
    let launcher : Launch.Launcher<HvBootInput> =
        { Isolation = 2
          Start = fun (image: HvBootInput) (owned: Launch.Root) ->
            guest.CleanExit <-
                HvVmm.vmRunNative image hostCpu owned (fun (link: HvLink.Link) -> guestStep binding guest deadline link)
            if guest.CleanExit then
                let finished : Launch.Instance =
                    { Cancel = (fun () -> Launch.revoke owned); Retired = (fun () -> guest.CleanExit) }
                Some finished
            else None }
    let need : Launch.Need = { Role = DevicePort.role; Optional = false }
    let program : Launch.Program<HvBootInput> = { Image = boot; Needs = [| need |]; MinimumIsolation = 2 }
    let launched : Launch.Instance option = Launch.launch launcher program root
    // The guest's link is gone, so close the root's send callback to it before
    // anything else uses the root. This also closes the device port, but only
    // requireFinished or abandon drains the hardware.
    Launch.revoke root
    if guest.Failure <> "" then abandon binding guest.Failure
    if not guest.CleanExit then abandon binding "ENV-EDU: vm run"
    match launched with
    | None -> abandon binding "ENV-EDU: vm launch refused after a clean run"
    | Some (instance: Launch.Instance) ->
        if not (instance.Retired ()) then abandon binding "ENV-EDU: vm launch not retired"
    if not guest.Ready then abandon binding "ENV-EDU: vm not acknowledged"
    requireFinished binding
    Launch.revoke parent

let private runGuest (binding: DevicePort.Binding) (image: FrozenBuf) (length: int<bytes>) : unit =
    // hvNativeBoot takes over one reference on Some, so add one for it to own.
    if not (bufFrozenRetain image) then abandon binding "ENV-EDU: vm image reference"
    match HvBoot.hvNativeBoot image length guestMiB with
    | None ->
        bufFrozenRelease image
        abandon binding "ENV-EDU: vm image"
    | Some (boot: HvBootInput) ->
        converse binding boot
        HvBoot.hvReleaseBootMedia boot.Media

// ---- host --------------------------------------------------------------------

let private host (broker: DeviceGrant.Broker, gate: Ring3Gate) : unit =
    let first : DeviceGrant.Lease = runProcess gate broker
    putS "[ENV-EDU] ring3 ok\n"
    let binding : DevicePort.Binding = bind broker "vm"
    // The old lease must stay dead while a new one is active.
    requireStale first "handover"
    EnvVmProbe.withImage (fun (image: FrozenBuf) (length: int<bytes>) -> runGuest binding image length)
    // Without an image, withImage returns and never calls back.
    if DevicePort.active binding then abandon binding "ENV-EDU: vm did not run"
    requireStale (DevicePort.lease binding) "vm exit"
    requireStale first "vm exit, first lease"
    DeviceGrant.close broker
    putS "[ENV-EDU] vm ok\n"
    putS "[ENV-EDU] revoked\n"

/// Call from pid 0 during exclusive boot. Never returns: only the host proc is
/// scheduled, so the rest of boot does not run.
let run (gate: Ring3Gate) : unit =
    let broker : DeviceGrant.Broker = DeviceGrant.reserveEdu ()
    let wire (child: ProcIdentity) : (DeviceGrant.Broker * Ring3Gate) option =
        // Ownership must move before the root is copied into the child's heap.
        DeviceGrant.move broker child
        Some (broker, gate)
    let id : ProcIdentity =
        spawnWithEndpointWiring "env-device" 0 (heapSize 8388608L<bytes>) 262144L<bytes> wire host
    if id = 0L<procidentity> then kernelPanic "ENV-EDU: host spawn"
    procSchedule 0
