/// Boots the test-only EFI image as a native VM environment and holds the Work
/// conversation in both directions: the guest calls the host over its granted
/// port, then the host calls the guest over the service port it hands back.
/// ENV-VM PASS also requires the image parser to refuse malformed images, a
/// clean power-off and every resource returned.
module EnvVmProbe

let private guestMiB = 1024
let private guestPages = 278528    // guest RAM plus 16384 pages for the VMM
let private hostCpu = 0
let private servicePortLane = 1
let private timeout = 120000L<ms>

let private workRole : Environment.Role = { Id = 1; Version = 1; Rights = 1 }

type private Stage = GuestRun | GuestQuiesce | AwaitPort | AwaitDone | AwaitStopped | Complete

type private Conversation =
    { Requests: RecvEndpoint
      Replies: SendEndpoint
      Deadline: Deadline
      mutable ServiceTx: SendEndpoint
      mutable ServiceRx: RecvEndpoint
      mutable Stage: Stage
      mutable CleanExit: bool }

let private fail (why: string) : bool =
    putS "[ENV-VM] FAIL "; putS why; nl ()
    false

/// Lend the test image to f, which must drop any reference it adds.
let withImage (f: FrozenBuf -> int<bytes> -> unit) : unit =
    let image = HvBoot.fwBootObject "opt/rbt-os/env-image" bufMaxBytes
    if image = noFrozenBuf then fail "opt/rbt-os/env-image is missing or unreadable" |> ignore
    else
        f image (bufFrozenLength image * 1<bytes>)
        bufFrozenRelease image

// ---- conversation: every function returns false to cancel the VM -------------

let private send (c: Conversation) (tx: SendEndpoint) (message: Environment.Work) (next: Stage) : bool =
    if WireIpc.trySend tx (endpointReceiverForSend tx) (Environment.WorkCodec.encode message) then
        c.Stage <- next
        true
    else fail "work send"

// accept returns false for a message that is out of order.
let private receive (rx: RecvEndpoint) (accept: Environment.Work -> bool) : bool =
    let length = endpointTryRecv rx
    if length = NOT_READY then true
    elif length < 0 then fail "work channel closed"
    else
        match WireIpc.receive rx length with
        | None -> fail "work record"
        | Some (frame: Wire.Frame) ->
            match Environment.WorkCodec.tryDecode frame with
            | Some message -> accept message || fail "work order"
            | None ->
                WireIpc.discard frame
                fail "work decode"

let private closeService (c: Conversation) : unit =
    endpointCloseSend c.ServiceTx |> ignore
    endpointCloseRecv c.ServiceRx |> ignore
    c.ServiceTx <- 0L<sendendpoint>
    c.ServiceRx <- 0L<recvendpoint>

let private acceptService (c: Conversation) (frame: Wire.Frame) : bool =
    match Environment.BootstrapCodec.tryDecode frame with
    | Some (Environment.Bootstrap.Grant (role, channel))
        when role.Id = workRole.Id && role.Version = workRole.Version && role.Rights = workRole.Rights ->
        let struct (tx, rx) = WireIpc.endpoints channel
        c.ServiceTx <- tx
        c.ServiceRx <- rx
        send c tx (Environment.Work.Run 41) AwaitDone
    | _ ->
        WireIpc.discard frame
        fail "service grant"

let private step (c: Conversation) (link: HvLink.Link) : bool =
    if deadlinePassed c.Deadline then fail "timeout"
    else
        match c.Stage with
        | GuestRun ->
            receive c.Requests (fun message ->
                match message with
                | Environment.Work.Run 41 -> send c c.Replies (Environment.Work.Done 42) GuestQuiesce
                | _ -> false)
        | GuestQuiesce ->
            receive c.Requests (fun message ->
                match message with
                | Environment.Work.Quiesce -> send c c.Replies Environment.Work.Stopped AwaitPort
                | _ -> false)
        | AwaitPort ->
            match HvLink.tryRecv link servicePortLane with
            | None -> true
            | Some frame -> acceptService c frame
        | AwaitDone ->
            receive c.ServiceRx (fun message ->
                match message with
                | Environment.Work.Done 42 -> send c c.ServiceTx Environment.Work.Quiesce AwaitStopped
                | _ -> false)
        | AwaitStopped ->
            receive c.ServiceRx (fun message ->
                match message with
                | Environment.Work.Stopped ->
                    closeService c
                    c.Stage <- Complete
                    true
                | _ -> false)
        // The guest powers off by itself. Its channels may already be closed.
        | Complete -> true

// ---- launch ------------------------------------------------------------------

// vmRunNative leaves the root active after a clean run, so Launch.launch must
// return an instance. CleanExit records the run's own result.
let private launch (c: Conversation) (boot: HvBootInput) (root: Launch.Root) : bool =
    let launcher : Launch.Launcher<HvBootInput> =
        { Isolation = 2
          Start = fun image scope ->
            c.CleanExit <- HvVmm.vmRunNative image hostCpu scope (step c)
            if c.CleanExit then
                let finished : Launch.Instance = { Cancel = (fun () -> ()); Retired = (fun () -> true) }
                Some finished
            else None }
    let need : Launch.Need = { Role = workRole; Optional = false }
    let program : Launch.Program<HvBootInput> = { Image = boot; Needs = [| need |]; MinimumIsolation = 2 }
    let launched = Launch.launch launcher program root
    // The guest's link is gone, so close the root's send callback to it before
    // anything else uses the root.
    Launch.revoke root
    match launched with
    | None -> fail (if c.CleanExit then "launch refused after a clean run" else "vm run")
    | Some (instance: Launch.Instance) ->
        let retired = instance.Retired () || fail "launch not retired"
        let clean = c.CleanExit || fail "vm run"
        retired && clean

let private converse (boot: HvBootInput) : bool =
    let struct (requestCtl, requestTx, requestRx) = endpointCreate 64
    let struct (replyCtl, replyTx, replyRx) = endpointCreate 64
    let withdrawals = [| 0 |]
    let withdraw () =
        withdrawals.[0] <- withdrawals.[0] + 1
        endpointRevoke requestCtl |> ignore
        endpointRevoke replyCtl |> ignore
    let port : Launch.Port =
        { Role = workRole; Channel = WireIpc.pair<unit> requestTx replyRx; Withdraw = withdraw }
    let whole : Launch.Budget = { Pages = guestPages; Threads = 1; Children = 1 }
    // A failed endpointCreate leaves a zero ticket, which root refuses.
    match Launch.root whole [| port |] with
    | None ->
        withdraw ()
        fail "parent root"
    | Some parent ->
        let c : Conversation =
            { Requests = requestRx; Replies = replyTx; Deadline = deadlineInMs timeout
              ServiceTx = 0L<sendendpoint>; ServiceRx = 0L<recvendpoint>
              Stage = GuestRun; CleanExit = false }
        let share : Launch.Budget = { Pages = guestPages; Threads = 1; Children = 0 }
        let ran =
            match Launch.derive parent share [| workRole |] with
            | None -> fail "derived root"
            | Some child ->
                let ok = launch c boot child // also revokes child
                closeService c
                ok
        let free = Launch.available parent
        let restored = free.Pages = whole.Pages && free.Threads = whole.Threads && free.Children = whole.Children
        Launch.revoke parent
        let talked = match c.Stage with Complete -> true | _ -> fail "conversation incomplete"
        let returned = restored || fail "launch budget not restored"
        let withdrawn = withdrawals.[0] = 1 || fail "port not withdrawn exactly once"
        ran && talked && returned && withdrawn

// hvNativeBoot takes over one reference, so add one for it to own.
let private runImage (image: FrozenBuf) (length: int<bytes>) : bool =
    if not (bufFrozenRetain image) then fail "image reference"
    else
        let passed =
            match HvBoot.hvNativeBoot image length guestMiB with
            | None ->
                bufFrozenRelease image
                fail "boot input"
            | Some boot ->
                let ok = converse boot
                HvBoot.hvReleaseBootMedia boot.Media
                ok
        let released = bufFrozenRefs image = 1 || fail "image references leaked"
        passed && released

let private verdict (passed: bool) : unit =
    putS (if passed then "ENV-VM PASS\n" else "ENV-VM FAIL\n")

// Any nonzero code names the failing case: see HvNative.verifyMalformed.
let private malformedRefused () : bool =
    let code = HvNative.verifyMalformed ()
    if code = 0 then true
    else
        putS "[ENV-VM] FAIL malformed image check "; putd code; nl ()
        false

let private worker () : unit =
    // Stays false if the malformed check fails or there is no image.
    let passed = [| false |]
    if malformedRefused () then
        withImage (fun image length -> passed.[0] <- runImage image length)
    verdict passed.[0]

/// Call from pid 0 during exclusive boot. Never returns: only the worker is
/// scheduled, so the rest of boot does not run.
let run () : unit =
    let id = spawnWithWiring "env-vm" 0 (heapSize 8388608L<bytes>) 262144L<bytes> (fun _ -> Some ()) worker ignore
    if id = 0L<procidentity> then
        fail "worker spawn" |> ignore
        verdict false
    procSchedule 0
