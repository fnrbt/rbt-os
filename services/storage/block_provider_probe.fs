/// Regression probe for BlockProvider over real endpoints and process heaps.
/// The parent owns every BlockLease session and provider server. Each worker
/// receives only scalar endpoint tickets and a mode, never a managed reference.
module BlockProviderProbe

[<Literal>]
let private Blocks = 32

[<Literal>]
let private Page = 4096

// BlockProvider.mount accepts only a pool formatted with this many slots.
[<Literal>]
let private Slots = 8

// Worker modes.
[<Literal>]
let private Store = 0
[<Literal>]
let private Load = 1
[<Literal>]
let private ZeroThenFill = 2
[<Literal>]
let private Bounds = 3
[<Literal>]
let private ReadOnly = 4
[<Literal>]
let private Blocked = 5

// Event results. Worker acknowledgements use Passed and Failed directly.
[<Literal>]
let private Served = 1
[<Literal>]
let private LaneClosed = 2
[<Literal>]
let private Cut = 3
[<Literal>]
let private Passed = 4
[<Literal>]
let private Failed = 5

let private leaseOk (result: BlockLease.BlockResult<unit>) =
    match result with
    | BlockLease.Ok () -> true
    | BlockLease.Err _ -> false

let private filled (value: byte) =
    let page = Array.zeroCreate<byte> Page
    for i = 0 to Page - 1 do page.[i] <- value
    page

let private allBytes (value: byte) (page: byte[]) =
    let mutable ok = true
    for i = 0 to Page - 1 do
        if page.[i] <> value then ok <- false
    ok

// Never zero, and 255 is coprime with the block size, so shifts show up.
let private patternByte i = byte (1 + (i * 37 + 11) % 255)

// ---- worker side ----

let private storeData (backend: BlockLease.BlockBackend) =
    match BlockPool.formatAndOpen backend Slots with
    | BlockPool.Err _ -> false
    | BlockPool.Ok catalog ->
        match BlockPool.provisionVolume catalog "data" 1 1 with
        | BlockPool.Err _ -> false
        | BlockPool.Ok owner ->
            match BlockLease.delegateSession owner true with
            | BlockLease.Err _ -> false
            | BlockLease.Ok session ->
                let page = Array.zeroCreate<byte> Page
                for i = 0 to Page - 1 do page.[i] <- patternByte i
                leaseOk (BlockLease.writeBlock session 0 page 0) && leaseOk (BlockLease.flush session)

let private loadData role channel =
    match BlockProvider.mount role channel with
    | None -> false
    | Some catalog ->
        match BlockPool.openOwner catalog "data" with
        | BlockPool.Err _ -> false
        | BlockPool.Ok owner ->
            match BlockLease.delegateSession owner false with
            | BlockLease.Err _ -> false
            | BlockLease.Ok session ->
                let page = Array.zeroCreate<byte> Page
                let mutable ok = leaseOk (BlockLease.readBlock session 0 page 0)
                for i = 0 to Page - 1 do
                    if page.[i] <> patternByte i then ok <- false
                ok

let private zeroThenFill (backend: BlockLease.BlockBackend) =
    let mutable ok = true
    let mutable i = 0
    while ok && i < Blocks do
        let page = filled 0xFFuy
        ok <- backend.ReadBlock (int64 i) page 0 && allBytes 0uy page
        i <- i + 1
    let mark = filled 0xA5uy
    i <- 0
    while ok && i < Blocks do
        ok <- backend.WriteBlock (int64 i) mark 0
        i <- i + 1
    let last = Array.zeroCreate<byte> Page
    ok && backend.Flush () && backend.ReadBlock (int64 (Blocks - 1)) last 0 && allBytes 0xA5uy last

// The provider must answer Failed: a closed lane or any other reply is wrong.
// Discard drops this side's buffer reference, whether or not it was sent.
let private rejected (transport: Wire.Transport) request =
    let frame = ScopedBlock.RequestCodec.encode request
    let reply = transport.Request frame
    WireIpc.discard frame
    match reply with
    | None -> false
    | Some answer ->
        let refused =
            match ScopedBlock.ResponseCodec.tryDecode answer with
            | Some (ScopedBlock.Failed _) -> true
            | _ -> false
        WireIpc.discard answer
        refused

let private forgedWrite transport index size =
    let h = bufAlloc size
    if h = 0 then false
    else
        bufFill h 0 size 0xA5
        rejected transport (ScopedBlock.Write (index, WireIpc.share h))

let private bounds (backend: BlockLease.BlockBackend) (transport: Wire.Transport) =
    let page = filled 0x5Auy
    // 1L <<< 32 truncates to block 0 if the client narrows before checking.
    let outside = [| -1L; int64 Blocks; 1L <<< 32; (1L <<< 32) + 1L; 0x7FFFFFFFFFFFFFFFL; -(1L <<< 32) |]
    let mutable ok = true
    for block in outside do
        if backend.ReadBlock block page 0 || backend.WriteBlock block page 0 then ok <- false
    let offsets = [| -1; 1; Page; 2147483647 |]
    for offset in offsets do
        if backend.ReadBlock 0L page offset || backend.WriteBlock 0L page offset then ok <- false
    // Bypass the client's checks, then prove the lane and data survived.
    ok
    && allBytes 0x5Auy page
    && rejected transport (ScopedBlock.Read -1)
    && rejected transport (ScopedBlock.Read Blocks)
    && rejected transport (ScopedBlock.Read 2147483647)
    && backend.ReadBlock 0L page 0 && allBytes 0uy page
    && backend.ReadBlock 1L page 0 && allBytes 0uy page
    // A short attachment is refused, and the lane stays usable. Block 1 is
    // written last so that a stale server page cannot pass for block 0.
    && backend.WriteBlock 0L (filled 0x5Auy) 0
    && backend.WriteBlock 1L (filled 0xC3uy) 0
    && forgedWrite transport 0 (Page - 1)
    && backend.ReadBlock 0L page 0 && allBytes 0x5Auy page
    && backend.ReadBlock 1L page 0 && allBytes 0xC3uy page

let private readOnly role channel (backend: BlockLease.BlockBackend) (transport: Wire.Transport) =
    let mutable ok = loadData role channel && not (backend.WriteBlock 0L (filled 0xA5uy) 0)
    // Target every block, so that one accepted write must damage the store.
    let mutable i = 0
    while ok && i < Blocks do
        ok <- forgedWrite transport i Page
        i <- i + 1
    ok && rejected transport ScopedBlock.Flush && loadData role channel

let private exercise (tx: SendEndpoint) (rx: RecvEndpoint) mode =
    let transport = WireIpc.transport tx rx 3000
    if mode = Blocked then
        match transport.Request (ScopedBlock.RequestCodec.encode ScopedBlock.Capacity) with
        | None -> true
        | Some reply ->
            WireIpc.discard reply
            false
    elif mode = Load then loadData BlockProvider.role (WireIpc.pair<unit> tx rx)
    else
        let role = if mode = ReadOnly then BlockProvider.readOnlyRole else BlockProvider.role
        let channel = WireIpc.pair<unit> tx rx
        match BlockProvider.connect role channel with
        | None -> false
        | Some backend ->
            backend.TotalBlocks = int64 Blocks &&
            (match mode with
             | Store -> storeData backend
             | ZeroThenFill -> zeroThenFill backend
             | Bounds -> bounds backend transport
             | ReadOnly -> readOnly role channel backend transport
             | _ -> false)

let private worker (tx: SendEndpoint, rx: RecvEndpoint, ack: SendEndpoint, mode: int) =
    bufCapStrict ()
    let ok = exercise tx rx mode
    endpointTrySend ack (if ok then Passed else Failed) |> ignore
    endpointCloseSend tx |> ignore
    endpointCloseRecv rx |> ignore
    endpointCloseSend ack |> ignore

// ---- parent side ----

let private pump server result mode =
    let mutable deadline = deadlineInMs 15000L<ms>
    let mutable live = true
    let mutable cut = false
    let mutable outcome = 0
    while outcome = 0 do
        let finished = Wrap (endpointRecvEvent result, fun n -> if n = Passed then Passed else Failed)
        let event =
            if not live then finished
            else
                let ev, serve = BlockProvider.wake server
                let request =
                    if mode = Blocked then
                        Wrap (ev, fun n ->
                            BlockProvider.close server
                            if n >= 0 then Cut else LaneClosed)
                    else
                        Wrap (ev, fun n ->
                            serve n
                            if n >= 0 then Served else LaneClosed)
                Choose (request, finished)
        match syncUntil event deadline with
        | Served -> ()
        | LaneClosed -> live <- false // a closed lane stays ready: stop watching it
        | Cut ->
            live <- false
            cut <- true
            // Shorter than the client's timeout, which would also yield None.
            deadline <- deadlineInMs 1500L<ms>
        | Passed -> outcome <- Passed
        | _ -> outcome <- Failed
    outcome = Passed && cut = (mode = Blocked)

/// Run one worker against one server. Always closes the server.
let private execute (server: BlockProvider.Server) (mode: int) =
    let struct (ctl, ack, result) = endpointCreate 4
    let struct (tx, rx) = WireIpc.endpoints (BlockProvider.port server).Channel
    let wire id =
        let childTx = endpointMoveSend tx id false
        let childRx = endpointMoveRecv rx id false
        let childAck = endpointMoveSend ack id false
        if childTx = 0L<sendendpoint> || childRx = 0L<recvendpoint> || childAck = 0L<sendendpoint> then None
        else Some (childTx, childRx, childAck, mode)
    let id = spawnWithEndpointWiring "block-probe" 0 (heapSize 2097152L<bytes>) 131072L<bytes> wire worker
    let started = int64 id <> 0L
    let passed = started && pump server result mode
    BlockProvider.close server // also releases a worker still waiting for a reply
    let retired = not started || waitRetired id (deadlineInMs 5000L<ms>)
    endpointRevoke ctl |> ignore
    passed && retired

let private onSession mode session =
    match BlockProvider.openPort session with
    | None -> false
    | Some server -> execute server mode

let private onVolume mode owner =
    match BlockLease.delegateSession owner true with
    | BlockLease.Err _ -> false
    | BlockLease.Ok session -> onSession mode session

let private onScratch mode =
    match BlockProvider.scratch Blocks with
    | None -> false
    | Some session -> onSession mode session

let private writePattern (session: BlockLease.SessionGrant) shift =
    let page = Array.zeroCreate<byte> Page
    for i = 0 to Page - 1 do page.[i] <- patternByte (i + shift)
    leaseOk (BlockLease.writeBlock session 0 page 0) && leaseOk (BlockLease.flush session)

let private holdsPattern (session: BlockLease.SessionGrant) shift =
    let page = Array.zeroCreate<byte> Page
    let mutable ok = leaseOk (BlockLease.readBlock session 0 page 0)
    for i = 0 to Page - 1 do
        if page.[i] <> patternByte (i + shift) then ok <- false
    ok

// Differs from the shift of 0 that Load expects in "data".
[<Literal>]
let private NotesShift = 1

// Each helper below mounts the guest pool afresh and drops that mount on
// return. Two live mounts would hold diverging copies of the pool metadata.
let private withNotes (session: BlockLease.SessionGrant) (check: BlockLease.SessionGrant -> bool) =
    match BlockProvider.notes session with
    | None -> false
    | Some notes ->
        let single =
            match BlockLease.capacity notes with
            | BlockLease.Ok blocks -> blocks = 1
            | BlockLease.Err _ -> false
        single && check notes

let private storeNotes (notes: BlockLease.SessionGrant) =
    let confined =
        match BlockLease.writeBlock notes 1 (filled 0xA5uy) 0 with
        | BlockLease.Err BlockLease.OutOfBounds -> true
        | _ -> false
    confined && writePattern notes NotesShift && holdsPattern notes NotesShift

let private loadNotes (notes: BlockLease.SessionGrant) = holdsPattern notes NotesShift

// Provision beside the notes volume, in the layout the Load worker expects.
let private provisionData (session: BlockLease.SessionGrant) =
    match BlockProvider.ofSession session with
    | None -> false
    | Some backend ->
        match BlockPool.mountExclusive backend (int64 Blocks) Slots with
        | BlockPool.Err _ -> false
        | BlockPool.Ok catalog ->
            match BlockPool.provisionVolume catalog "data" 1 1 with
            | BlockPool.Err _ -> false
            | BlockPool.Ok owner ->
                match BlockLease.delegateSession owner true with
                | BlockLease.Err _ -> false
                | BlockLease.Ok data -> writePattern data 0

/// The launcher's own path: a local initialized volume and its notes lease.
let private notesLease () =
    match BlockProvider.scratch Blocks with
    | None -> false
    | Some session ->
        BlockProvider.initialize session
        && withNotes session storeNotes
        && withNotes session loadNotes
        && provisionData session
        && onSession Load session
        && withNotes session loadNotes

// The source is writable, so only the re-export can be refusing the writes.
let private onReadOnly owner =
    match BlockLease.delegateSession owner true with
    | BlockLease.Err _ -> false
    | BlockLease.Ok session ->
        match BlockProvider.openPort session with
        | None -> false
        | Some source ->
            let budget: Launch.Budget = { Pages = 0; Threads = 0; Children = 1 }
            let childBudget: Launch.Budget = { Pages = 0; Threads = 0; Children = 0 }
            let ok =
                match Launch.root budget [| BlockProvider.port source |] with
                | None -> false
                | Some root ->
                    let ok =
                        match BlockProvider.reexportReadOnly root childBudget source with
                        | None -> false
                        | Some (_, server) -> execute server ReadOnly
                    Launch.revoke root // includes the derived child root
                    ok
            BlockProvider.close source
            ok

let private step name ok =
    if not ok then putS ("[BLOCK-PROVIDER] FAIL " + name + "\n")
    ok

let private volumes first second =
    step "nested store" (onVolume Store first)
    && step "remount" (onVolume Load first)
    && step "sibling zero" (onVolume ZeroThenFill second)
    && step "sibling isolation" (onVolume Load first)
    && step "read-only" (onReadOnly first)
    && step "read-only left data intact" (onVolume Load first)
    && step "forced close" (onVolume Blocked first)
    && step "remount after forced close" (onVolume Load first)

let private scratches () =
    step "scratch" (onScratch ZeroThenFill)
    && step "scratch persistence" (onScratch ZeroThenFill)
    && step "bounds" (onScratch Bounds)
    && step "notes lease" (notesLease ())

/// False on any failure; the failing step is logged. Never panics.
let run () : bool =
    // Two 32-block volumes plus pool metadata.
    match BlockLease.format (BlockLease.createRamBackend 96) 2 with
    | BlockLease.Err _ -> step "pool format" false
    | BlockLease.Ok pool ->
        match BlockLease.createVolume pool Blocks Blocks with
        | BlockLease.Err _ -> step "first volume" false
        | BlockLease.Ok first ->
            let ok =
                match BlockLease.createVolume pool Blocks Blocks with
                | BlockLease.Err _ -> step "second volume" false
                | BlockLease.Ok second ->
                    let ok = volumes first second && scratches ()
                    let deleted = leaseOk (BlockLease.deleteVolume second)
                    step "second cleanup" deleted && ok
            let deleted = leaseOk (BlockLease.deleteVolume first)
            step "first cleanup" deleted && ok
