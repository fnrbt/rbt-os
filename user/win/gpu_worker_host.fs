module GpuWorkerHost

open Rbt.Stdlib

// One ring-3 GPU worker serves up to eight independent render lanes. The host
// runs one batch at a time and holds at most one undelivered completion per
// lane, so a client that stops reading delays only itself.
//
// An installed worker has two fixed lanes. The other six are minted on request for
// the holder of its Render.Factory, which is trusted; see user/render.fs. A minted
// lane ends when its client closes or dies. The worker must then confirm that it
// disposed of the session before the lane's tag is used again. A lane whose reset
// is refused is retired, and the others go on. The owner runs until its fixed lanes,
// its minted lanes and its factory have all closed.

let maxLanes = 8
// Lanes of an installed worker that are wired at boot and never reused.
let private fixedLanes = 2

// A ring tag is the host's lane index, plus this flag to end the lane's session.
let private closeLane = 0x200u
let private serialBytes = 4
// From RingLink.trySendFrozen: this grant was not sent, but the link is intact.
let private noMemory = -12
let private unreadable = -14
let private readbackTag = 2u
let private maxReadback = 64 * 1024 * 1024
let private pumpSteps = 64000000

// The one message that provisions an installed worker: tag, 0, image grant, 0.
let private provisionTag = 1
// The smallest ring with room for four words.
let private provisionRingWords = 8
let private maxInstalledImage = 64 * 1024 * 1024

type private Lane =
    { Tag: uint32
      Requests: RecvEndpoint
      Replies: SendEndpoint
      ReplyWords: int      // room in Replies that means it is empty
      mutable Open: bool
      mutable Active: bool // the worker may hold a session for this lane
      mutable Spare: bool  // a new client may take this tag
      mutable Exported: bool // this session's first image has been logged
      mutable Backend: int // last one logged for this session, or 0
      mutable Serial: int  // last request accepted
      mutable Owed: bool   // Kind and Handle have not been delivered yet
      mutable Kind: int
      mutable Handle: int }

// The owner's ends of a Render.Factory.
type private Issuer =
    { Mints: RecvEndpoint
      Announce: SendEndpoint
      mutable Accepting: bool }

let private newLane index requests replies replyWords : Lane =
    { Tag = uint32 (index + 1); Requests = requests; Replies = replies; ReplyWords = replyWords
      Open = true; Active = false; Spare = false; Exported = false; Backend = 0
      Serial = 0; Owed = false; Kind = Render.failed; Handle = 0 }

// A tag that has no client yet.
let private spareLane index : Lane =
    let lane = newLane index 0L<recvendpoint> 0L<sendendpoint> Render.completionWords
    lane.Open <- false
    lane.Spare <- true
    lane

// Snapshot the moved SHM while the worker is stopped. No guest mapping
// survives in the compositor, and no alias of a client's grant enters PAL.
let private snapshot cap size =
    let h = bufAllocTry size
    let mutable ok = h > 0
    let mutable offset = 0
    while ok && offset < size do
        match Shm.framePtr cap (offset / Shm.PageSize) with
        | Shm.Err _ -> ok <- false
        | Shm.Ok frame ->
            let count = min (size - offset) Shm.PageSize
            kCopy (bufAtK (bufH h) offset count) frame (count * 1<bytes>)
            offset <- offset + count
    if ok then h
    else
        if h > 0 then bufRelease h
        0

// ---- worker transport: an Error here is terminal for every lane -------------

let private putWord (data: byte[]) offset value =
    for i = 0 to 3 do data.[offset + i] <- byte ((value >>> (8 * i)) &&& 255)

let private rejected = "worker ring rejected a request"

// Send the serial and a valid envelope as one message, inline when it fits in a
// slot and otherwise as a kernel snapshot. The ring is empty between batches and
// the worker has consumed the previous snapshot, so neither can be refused as
// full. Ok false means an unreadable grant or no memory for the snapshot: the
// worker has seen nothing.
let private sendRequest link (lane: Lane) grant length : Result<bool, string> =
    if length <= RingLink.maxData - serialBytes then
        match bufFrozenBytes grant length with
        | None -> Ok false
        | Some commands ->
            let message : byte[] = Array.zeroCreate (serialBytes + length)
            putWord message 0 lane.Serial
            Array.blit commands 0 message serialBytes length
            if RingLink.trySend link lane.Tag message = message.Length then Ok true else Error rejected
    else
        let message : byte[] = Array.zeroCreate serialBytes
        putWord message 0 lane.Serial
        let sent = RingLink.trySendFrozen link lane.Tag message grant
        if sent = serialBytes then Ok true
        elif sent = noMemory || sent = unreadable then Ok false
        else Error rejected

// Run the worker until it answers the message just sent.
let private awaitCompletion (worker: PalProbe.ChanWorkerSession) link (lane: Lane) serial
    : Result<struct (int * int * int), string> =
    match worker.PumpUntilPending pumpSteps with
    | Error reason -> Error reason
    | Ok () ->
        match RingLink.tryRecv link with
        | Error reason -> Error reason
        | Ok None -> Error "missing worker completion"
        | Ok (Some (tag, data)) ->
            if tag <> lane.Tag || data.Length <> 16 || BitConverter.ToInt32(data, 0) <> serial then
                Error "mismatched worker completion"
            else
                Ok (struct (BitConverter.ToInt32(data, 4), BitConverter.ToInt32(data, 8), BitConverter.ToInt32(data, 12)))

// The channel carries only the readback of the current batch. Serials repeat
// across lanes, so a message left behind could reach the wrong client.
let private channelReadable (worker: PalProbe.ChanWorkerSession) =
    (OsChan.poll worker.Channel &&& OsChan.PollReadable) <> 0

// The sidecar header is the serial, width and height.
let private readbackHeaderBytes = 12

// Zero by zero marks a generic buffer readback. Anything else must be the exact
// shape of tightly packed 32-bit pixels. The bounds keep the product in range.
let private extentValid width height size =
    (width = 0 && height = 0) ||
    (width > 0 && width <= Render.maxReadbackExtent && height > 0 && height <= Render.maxReadbackExtent &&
     int64 width * int64 height * 4L = int64 size)

let private takeReadback (worker: PalProbe.ChanWorkerSession) serial size : Result<struct (int * int), string> =
    if size < 1 || size > maxReadback then Error "invalid readback length"
    else
        match OsChan.tryRecvFramedWithCap worker.Channel with
        | Error reason -> Error reason
        | Ok None -> Error "missing readback"
        | Ok (Some (tag, body, sidecar)) ->
            match sidecar with
            | OsChan.ShmCap cap ->
                let framed = tag = readbackTag && body.Length = readbackHeaderBytes
                let width = if framed then BitConverter.ToInt32(body, 4) else 0
                let height = if framed then BitConverter.ToInt32(body, 8) else 0
                let valid =
                    framed && BitConverter.ToInt32(body, 0) = serial && extentValid width height size &&
                    Shm.sizeBytes cap >= int64 size && not (channelReadable worker)
                let h = if valid then snapshot cap size else 0
                Shm.release cap
                // Render.readbackFits reads these. A generic readback keeps zeros.
                if h > 0 && width > 0 then
                    bufMetaSet h 0 width
                    bufMetaSet h 1 height
                if not valid then Error "invalid readback"
                else Ok (struct ((if h > 0 then Render.readback else Render.failed), h))
            | OsChan.FrozenBufCap fb ->
                bufFrozenRelease fb
                Error "unexpected frozen buffer"
            | _ -> Error "readback without shared memory"

// Turn a completion into a kind and an owned buffer. Failing to allocate or
// redeem on the host side fails this batch only.
let private takeResult (worker: PalProbe.ChanWorkerSession) serial kind value : Result<struct (int * int), string> =
    if kind = Render.readback then takeReadback worker serial value
    elif channelReadable worker then Error "unexpected worker data"
    elif kind = Render.image && value > 0 then
        let h = worker.TakeImage value
        if h > 0 then Ok (struct (Render.image, h)) else Ok (struct (Render.failed, 0))
    elif (kind = Render.failed || kind = Render.completed) && value = 0 then Ok (struct (kind, 0))
    else Error "invalid worker completion"

// Collect the result of the request that sendRequest queued for this lane.
let private finishRender worker link (lane: Lane) : Result<struct (int * int), string> =
    lane.Active <- true
    match awaitCompletion worker link lane lane.Serial with
    | Error reason -> Error reason
    | Ok (struct (kind, backend, value)) ->
        if backend <> 1 && backend <> 2 then Error "invalid worker backend"
        else
            let result = takeResult worker lane.Serial kind value
            match result with
            | Ok (struct (outcome, _)) when outcome <> Render.failed ->
                // Not for every batch: only the first success, and any change.
                if backend <> lane.Backend then
                    lane.Backend <- backend
                    if backend = 2 then putS "[WIN-GPU] backend=virgl\n"
                    else putS "[WIN-GPU] backend=software\n"
                // Once per session. The ticket is the worker's, not a host handle.
                if outcome = Render.image && not lane.Exported then
                    lane.Exported <- true
                    putS "[WIN-GPU] first image lane="; putd (int lane.Tag)
                    putS " serial="; putd lane.Serial
                    putS " ticket="; putd value; nl ()
            | Ok _ ->
                putS "[WIN-GPU] render failed lane="; putd (int lane.Tag)
                putS " serial="; putd lane.Serial; nl ()
            | Error _ -> ()
            result

// End the worker's session. Ok true means it is disposed of, so its tag is unused.
// Ok false means the worker answered, but could not reset this lane.
let private closeSession worker link (lane: Lane) : Result<bool, string> =
    if not lane.Active then Ok true
    else
        lane.Active <- false
        // A close message carries serial 0 and nothing else.
        if RingLink.trySend link (lane.Tag ||| closeLane) (Array.zeroCreate serialBytes) <> serialBytes then Error rejected
        else
            match awaitCompletion worker link lane 0 with
            | Error reason -> Error reason
            | Ok (struct (kind, _, value)) ->
                if value <> 0 || channelReadable worker then Error "invalid close completion"
                elif kind = Render.completed then Ok true
                elif kind = Render.failed then
                    putS "[WIN-GPU] reset refused, retired lane="; putd (int lane.Tag); nl ()
                    Ok false
                else Error "invalid close completion"

// ---- client lanes -----------------------------------------------------------

let private dropResult (lane: Lane) =
    if lane.Handle > 0 then bufRelease lane.Handle
    lane.Handle <- 0
    lane.Owed <- false

// Closing Requests drops the grants still queued there. The client can still read
// a completion already sent, then sees the end and fails everything outstanding.
let private disconnect (lane: Lane) =
    if lane.Open then
        lane.Open <- false
        dropResult lane
        endpointCloseSend lane.Replies |> ignore
        endpointCloseRecv lane.Requests |> ignore

// False if the client is gone. A full reply ring keeps the completion owed.
let private deliver scratch (lane: Lane) =
    kWr32 scratch 0<bytes> lane.Serial
    kWr32 scratch 4<bytes> lane.Kind
    // An installed lane's larger ring could take a second completion.
    let room = endpointSendRoom lane.Replies
    let sent =
        if room >= 0 && room < lane.ReplyWords then 0
        else
            endpointTrySendRecordBufTo lane.Replies (endpointSenderForRecv lane.Requests)
                scratch Render.completionBytes lane.Handle
    if sent <> 0 then dropResult lane
    sent <> ENDPOINT_CLOSED

// Redeem the envelope and send it. Either way of sending copies it, so the grant
// is returned before the worker runs. Ok false means the worker has seen nothing.
let private forward link (lane: Lane) length h : Result<bool, string> =
    let grant = bufFrozenReceive lane.Requests h
    let sent =
        if Render.validEnvelopeLength length && bufFrozenLength grant = length then sendRequest link lane grant length
        else Ok false
    bufFrozenRelease grant
    sent

// One step for a ready lane. Ok false means this lane has ended. That includes a
// batch that cannot be forwarded: later ones may depend on it, and the worker
// would refuse the gap in the serials. Ending the lane fails them all at once,
// without waiting for reply room.
let private serve worker link scratch (lane: Lane) : Result<bool, string> =
    if lane.Owed then Ok (deliver scratch lane)
    else
        let struct (tag, length, h, serial) = endpointTryRecv4 lane.Requests
        // Requests are queued whole. A readable lane without one (NOT_READY) holds a
        // fragment, which would stay readable forever, so that ends the lane too.
        if tag <> Render.requestTag || serial <> lane.Serial + 1 then Ok false
        else
            lane.Serial <- serial
            match forward link lane length h with
            | Error reason -> Error reason
            | Ok false ->
                putS "[WIN-GPU] request not forwarded, closing lane="; putd (int lane.Tag)
                putS " serial="; putd serial; nl ()
                Ok false
            | Ok true ->
                match finishRender worker link lane with
                | Error reason -> Error reason
                | Ok (struct (kind, handle)) ->
                    lane.Kind <- kind
                    lane.Handle <- handle
                    lane.Owed <- true
                    Ok (deliver scratch lane)

// A lane with an owed completion waits for reply room, not for more requests.
let private laneReady (lane: Lane) =
    if not lane.Open then Never
    elif lane.Owed then EndpointWritable (lane.Replies, lane.ReplyWords)
    else EndpointReadable lane.Requests

// ---- minted lanes -----------------------------------------------------------

let private closeIssuer (issuer: Issuer) =
    if issuer.Accepting then
        issuer.Accepting <- false
        endpointCloseRecv issuer.Mints |> ignore

let private ticketOf (token: int64) = int (token >>> 32)
let private tokenOf ring ticket = (int64 ticket <<< 32) ||| (int64 ring &&& 0xFFFFFFFFL)

// True if this owner already uses one of the two rights.
let private inUse (issuer: Issuer) (lanes: Lane[]) request reply =
    let same (lane: Lane) =
        lane.Open && (ticketOf (int64 lane.Requests) = ticketOf request ||
                      ticketOf (int64 lane.Replies) = ticketOf reply)
    ticketOf request = ticketOf (int64 issuer.Mints) || Array.exists same lanes

// Take the mint request that is ready. Returns true if it opened a lane. The words
// are only names: they convey nothing unless this process holds both rights, the
// factory's holder has both other ends, and neither right is already in use.
// Anything else is not known to be ours to close, so it is left alone.
let private admit (issuer: Issuer) (lanes: Lane[]) : bool =
    let struct (ring, ticket, replyRing, replyTicket) = endpointTryRecv4 issuer.Mints
    if ring < 0 then
        // The holder has gone, or left a fragment as in serve.
        closeIssuer issuer
        false
    else
        let request = tokenOf ring ticket
        let reply = tokenOf replyRing replyTicket
        let requests = request * 1L<recvendpoint>
        let replies = reply * 1L<sendendpoint>
        // The factory cannot move while words are queued. If it moves after this
        // read, the holder has already revoked the pair, and nothing matches.
        let sender = endpointSenderForRecv issuer.Mints
        let valid =
            sender > 0 && not (inUse issuer lanes request reply) &&
            endpointSenderForRecv requests = sender && endpointReceiverForSend replies = sender &&
            // An empty ring of exactly one completion, as deliver expects.
            endpointSendRoom replies = Render.completionWords
        if not valid then false
        else
            let mutable slot = 0
            while slot < lanes.Length && not lanes.[slot].Spare do slot <- slot + 1
            if slot < lanes.Length && endpointTrySend replies Render.mintAccepted = 1 then
                lanes.[slot] <- newLane slot requests replies Render.completionWords
                true
            else
                endpointCloseSend replies |> ignore
                endpointCloseRecv requests |> ignore
                false

// Choose tries its first event first, so rotate which one comes first. The index
// after the last lane is the factory's.
let private nextReady (lanes: Lane[]) (issuer: Issuer) first =
    let count = lanes.Length + 1
    let mutable ready = Never
    for i = count - 1 downto 0 do
        let index = (first + i) % count
        let event =
            if index < lanes.Length then laneReady lanes.[index]
            elif issuer.Accepting then EndpointReadable issuer.Mints
            else Never
        ready <- Choose (Wrap (event, fun _ -> index), ready)
    sync ready 0

let private serveLanes worker link scratch (lanes: Lane[]) (issuer: Issuer) =
    // An installed lane can already have ended when it was announced.
    let mutable live = 0
    for lane in lanes do
        if lane.Open then live <- live + 1
    let mutable first = 0
    let mutable fault = ""
    while (live > 0 || issuer.Accepting) && fault = "" do
        let index = nextReady lanes issuer first
        first <- (index + 1) % (lanes.Length + 1)
        if index = lanes.Length then
            if admit issuer lanes then live <- live + 1
        else
            let lane = lanes.[index]
            match serve worker link scratch lane with
            | Error reason -> fault <- reason
            | Ok true -> ()
            | Ok false ->
                disconnect lane
                live <- live - 1
                // Closing the worker itself ends the last session.
                if live > 0 || issuer.Accepting then
                    match closeSession worker link lane with
                    | Error reason -> fault <- reason
                    | Ok reset -> lane.Spare <- reset && index >= fixedLanes
    if fault <> "" then
        putS "[WIN-GPU] channel: "; putS fault; nl ()

// Where the worker process gets its image.
type private Source =
    | Granted of FrozenBuf      // shared with this process when it was spawned
    | Installed of RecvEndpoint * Issuer // sent later by the provider, at most once

// Block until the provider sends the image or closes its end. The grant is
// redeemed before the channel closes, because closing drops whatever is still
// queued there: a refused grant, or any message after the first.
let private receiveInstalled (provision: RecvEndpoint) : FrozenBuf =
    sync (EndpointReadable provision) 0 |> ignore
    let struct (tag, target, h, extra) = endpointTryRecv4 provision
    let image =
        if tag = provisionTag && target = 0 && h > 0 && extra = 0 then bufFrozenReceive provision h
        else noFrozenBuf
    endpointCloseRecv provision |> ignore
    let size = if image = noFrozenBuf then 0 else bufFrozenLength image
    if size > 0 && size <= maxInstalledImage then image
    else
        bufFrozenRelease image
        putS "[WIN-GPU] no installed worker image\n"
        noFrozenBuf

// The image, held by this process, or noFrozenBuf.
let private takeImage (source: Source) : FrozenBuf =
    match source with
    | Granted elf -> if bufFrozenTake elf then elf else noFrozenBuf
    | Installed (provision, _) -> receiveInstalled provision

// Tell each client of an installed worker that its lane is served from now on. The
// reply rings are empty, so a send fails only if that client is gone. That ends
// its own lane and no other. The factory's holder is told last.
let private announce (source: Source) (lanes: Lane[]) : unit =
    match source with
    | Granted _ -> ()
    | Installed (_, issuer) ->
        for lane in lanes do
            let sent = endpointTrySend4 lane.Replies Render.readyWord0 Render.readyWord1 Render.readyWord2 Render.readyWord3
            if sent <> 1 then disconnect lane
        if endpointTrySend issuer.Announce Render.factoryServing <> 1 then closeIssuer issuer
        endpointCloseSend issuer.Announce |> ignore

let private run (gate, source, wired: Lane[]) =
    bufCapStrict ()
    let elf = takeImage source
    if elf <> noFrozenBuf then
        let image = bufFrozenBytes elf (bufFrozenLength elf)
        bufFrozenRelease elf
        match image with
        | None -> putS "[WIN-GPU] invalid ELF grant\n"
        | Some bytes ->
            match PalProbe.openRingWorker gate bytes 65536 with
            | Error reason -> putS "[WIN-GPU] open: "; putS reason; nl ()
            | Ok worker ->
                let issuer : Issuer =
                    match source with
                    | Installed (_, issuer) -> issuer
                    | Granted _ ->
                        { Mints = 0L<recvendpoint>; Announce = 0L<sendendpoint>; Accepting = false }
                let lanes =
                    if not issuer.Accepting then wired
                    else
                        let spares = Array.init (maxLanes - wired.Length) (fun i -> spareLane (wired.Length + i))
                        Array.append wired spares
                let m = msgAlloc (int Render.completionBytes)
                match worker.Ring with
                | Some link when m > 0 ->
                    announce source wired
                    serveLanes worker link (msgPayloadK m) lanes issuer
                | _ -> putS "[WIN-GPU] open: no ring or scratch memory\n"
                if m > 0 then msgRelease m
                // Wake the clients before the slower worker teardown.
                closeIssuer issuer
                for lane in lanes do disconnect lane
                worker.Close ()
    // Every other exit retires this process, which closes its lanes.

let private wireLane installed index =
    let struct (requestCtl, submit, requests) = endpointCreate Render.requestRingWords
    let struct (resultCtl, replies, result) =
        endpointCreate (if installed then Render.installedRingWords else Render.completionRingWords)
    let lane =
        newLane index requests replies (if installed then Render.installedReplyWords else Render.completionWords)
    let port = if installed then Render.createInstalled submit result else Render.create submit result
    struct (port, lane, requestCtl, resultCtl)

// Spawn the owner of these lanes. bind gives the child its image source, or None.
// On failure the lanes are revoked.
let private launch gate (wired: struct (Render.Port * Lane * EndpointCtl * EndpointCtl)[])
                   (bind: ProcIdentity -> Source option) : bool =
    let wire child =
        let move (lane: Lane) : Lane =
            { lane with
                Requests = endpointMoveRecv lane.Requests child false
                Replies = endpointMoveSend lane.Replies child false }
        let bound : Lane[] = Array.map (fun struct (_, lane, _, _) -> move lane) wired
        let missing (lane: Lane) = int64 lane.Requests = 0L || int64 lane.Replies = 0L
        if Array.exists missing bound then None
        else
            match bind child with
            | None -> None
            | Some source -> Some (gate, source, bound)
    let owner = spawnWithEndpointWiring "win-gpu" 0 (heapSize 805306368L<bytes>) 524288L<bytes> wire run
    if int64 owner <> 0L then true
    else
        for i = 0 to wired.Length - 1 do
            let struct (_, _, requestCtl, resultCtl) = wired.[i]
            endpointRevoke requestCtl |> ignore
            endpointRevoke resultCtl |> ignore
        putS "[WIN-GPU] owner unavailable\n"
        false

/// Start one worker with 1 to maxLanes independent lanes, and return the client
/// port of each. Consumes the caller's ELF grant. Returns no ports on failure.
let startLanes gate elf count : Render.Port[] =
    if elf = noFrozenBuf then [||]
    elif count < 1 || count > maxLanes then
        bufFrozenRelease elf
        [||]
    else
        let wired = Array.init count (fun index -> wireLane false index)
        let started = launch gate wired (fun child -> if bufFrozenShare elf child then Some (Granted elf) else None)
        bufFrozenRelease elf
        if started then Array.map (fun struct (port, _, _, _) -> port) wired else [||]

/// Start the owner of two independent lanes whose one worker gets its image later.
/// Returns the send end for the trusted provider, which sends the image once with
/// bufFrozenSend4 tx 1 0 image 0, or closes it to start nothing. Neither port takes
/// submissions until Render.readyForDraw, and each is announced separately. The
/// factory lets its trusted holder mint up to six more lanes at a time on the same
/// worker. Returns a zero endpoint, no ports and no factory on failure.
let startInstalled gate
    : struct (SendEndpoint * Render.Port option * Render.Port option * Render.Factory option) =
    let struct (provisionCtl, provider, provision) = endpointCreate provisionRingWords
    let struct (mintCtl, mintRequests, mints) = endpointCreate Render.factoryRingWords
    let struct (announceCtl, announcer, announced) = endpointCreate Render.factoryRingWords
    let wired = Array.init fixedLanes (fun index -> wireLane true index)
    let bind child =
        let moved = endpointMoveRecv provision child false
        let issuer : Issuer =
            { Mints = endpointMoveRecv mints child false
              Announce = endpointMoveSend announcer child false
              Accepting = true }
        if int64 moved = 0L || int64 issuer.Mints = 0L || int64 issuer.Announce = 0L then None
        else Some (Installed (moved, issuer))
    if launch gate wired bind then
        let struct (first, _, _, _) = wired.[0]
        let struct (second, _, _, _) = wired.[1]
        struct (provider, Some first, Some second, Some (Render.createFactory mintRequests announced))
    else
        endpointRevoke provisionCtl |> ignore
        endpointRevoke mintCtl |> ignore
        endpointRevoke announceCtl |> ignore
        struct (0L<sendendpoint>, None, None, None)

/// The two lanes of the existing Win32 desktop.
let start gate elf =
    let ports = startLanes gate elf 2
    if ports.Length = 2 then struct (Some ports.[0], Some ports.[1]) else struct (None, None)
