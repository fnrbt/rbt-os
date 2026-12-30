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

// ---- accelerated lane rules: pure, so that tests can call them ---------------

// A ring tag with this flag asks the worker to open the lane's session on virgl.
// Only the host writes ring tags, so a client cannot send it.
let private startLane = 0x800u
let private virglBackend = 2
// Successful images, and separately readbacks, that an accelerated lane logs.
let private maxStrictLogs = 16

// Private startup control of a strict lane, which is always lane 1. It runs once,
// before the lane is announced and before any render serial. Words are little-endian.
//   host, two adjacent frames, both queued before the worker runs:
//     tag 0x801, 4 bytes: 0
//     tag 0x001, 8 bytes: 0, challenge
//   worker, one frame and no sidecar:
//     tag 0x001, 16 bytes: challenge ||| profile bits, Render.completed, 2 (virgl), 0
//   challenge = 0x80000000 ||| (the host process's spawn serial <<< 2)
//   profile bits = the low two bits of a Render profile word
// Spawn serials never repeat, so neither do challenges. The first word of the answer
// is not a serial: only openAccelerated reads it this way. Every other reply must
// repeat a serial that is not negative, so it cannot carry a challenge.
let private startupLane = 1u
let private maxChallengeSpawn = 0x1fffffff

/// The startup challenge of the host with this spawn serial, or 0, which is never a
/// challenge, if the serial does not fit. It is not truncated: that could repeat one.
let startupChallenge (spawn: int) : int =
    if spawn < 1 || spawn > maxChallengeSpawn then 0
    else int (0x80000000u ||| (uint32 spawn <<< 2))

/// True if this word is the challenge with any profile bits.
let echoesChallenge (challenge: int) (word: int) : bool =
    challenge < 0 && (challenge &&& 3) = 0 && (word ||| 3) = (challenge ||| 3)

/// Why the answer to the startup control is refused, or "" if it is accepted.
/// The four words of the answer are echo, kind, backend and value.
/// sidecar: the worker's channel has a message. virgl: vgpuIsVirglReady () now.
let acceleratedStartupFault (challenge: int) (echo: int) (kind: int) (backend: int) (value: int) (sidecar: bool) (virgl: bool) : string =
    if backend <> virglBackend then "startup backend is not virgl"
    elif not virgl then "virgl is not ready"
    elif kind <> Render.completed then "worker refused startup"
    elif not (echoesChallenge challenge echo) then "mismatched startup challenge"
    elif value <> 0 then "invalid startup value"
    elif sidecar then "unexpected startup sidecar"
    else ""

/// True if a frame from the worker has the tag and length of a reply for this lane.
let replyShaped (lane: uint32) (tag: uint32) (length: int) : bool = tag = lane && length = 16

/// True if the first word of a reply is the serial it must answer: a request's, or 0
/// for a close. A startup challenge is negative, so it never is.
let answersSerial (serial: int) (word: int) : bool = serial >= 0 && word = serial

/// Why a completion on an accelerated lane is refused, or "" if it is accepted.
/// Only a readback has a sidecar, and it must have one.
let acceleratedCompletionFault (kind: int) (backend: int) (value: int) (sidecar: bool) (virgl: bool) : string =
    if backend <> virglBackend then "accelerated completion backend is not virgl"
    elif not virgl then "virgl is no longer ready"
    elif kind = Render.readback then
        if value < 1 || value > maxReadback then "invalid readback length"
        elif not sidecar then "missing readback"
        else ""
    elif sidecar then "unexpected worker data"
    elif kind = Render.image then
        if value > 0 then "" else "invalid image ticket"
    elif kind = Render.completed || kind = Render.failed then
        if value = 0 then "" else "invalid completion value"
    else "invalid completion kind"

/// An accelerated lane takes generic buffer readbacks only. Any other extent means
/// presented pixels, which only the software backend returns.
let acceleratedReadbackExtent (width: int) (height: int) : bool = width = 0 && height = 0

type private Lane =
    { Tag: uint32
      Strict: bool         // accelerated: the rules above apply to every completion
      Requests: RecvEndpoint
      Replies: SendEndpoint
      ReplyWords: int      // room in Replies that means it is empty
      mutable Open: bool
      mutable Active: bool // the worker may hold a session for this lane
      mutable Spare: bool  // a new client may take this tag
      mutable Exported: bool // this session's first image has been logged
      mutable ImageLogs: int    // strict lane: images logged, up to maxStrictLogs
      mutable ReadbackLogs: int // strict lane: readbacks logged, up to maxStrictLogs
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
    { Tag = uint32 (index + 1); Strict = false; Requests = requests; Replies = replies; ReplyWords = replyWords
      Open = true; Active = false; Spare = false; Exported = false
      ImageLogs = 0; ReadbackLogs = 0; Backend = 0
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

// The second startup frame: 0, then the challenge.
let private startupMessage (challenge: int) : byte[] =
    let message : byte[] = Array.zeroCreate 8
    putWord message 4 challenge
    message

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

// Run the worker once, until it answers what was just sent. Returns the four words of
// its reply for this lane. The caller must check the first one.
let private awaitReply (worker: PalProbe.ChanWorkerSession) link (lane: Lane)
    : Result<struct (int * int * int * int), string> =
    match worker.PumpUntilPending pumpSteps with
    | Error reason -> Error reason
    | Ok () ->
        match RingLink.tryRecv link with
        | Error reason -> Error reason
        | Ok None -> Error "missing worker completion"
        | Ok (Some (tag, data)) ->
            if not (replyShaped lane.Tag tag data.Length) then Error "mismatched worker completion"
            else
                Ok (struct (BitConverter.ToInt32(data, 0), BitConverter.ToInt32(data, 4),
                            BitConverter.ToInt32(data, 8), BitConverter.ToInt32(data, 12)))

// awaitReply for a request or a close, whose reply must repeat its serial.
let private awaitCompletion worker link (lane: Lane) serial : Result<struct (int * int * int), string> =
    match awaitReply worker link lane with
    | Error reason -> Error reason
    | Ok (struct (word, kind, backend, value)) ->
        if answersSerial serial word then Ok (struct (kind, backend, value))
        else Error "mismatched worker completion"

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

let private takeReadback (worker: PalProbe.ChanWorkerSession) strict serial size : Result<struct (int * int), string> =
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
                    (not strict || acceleratedReadbackExtent width height) &&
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
// redeem on the host side fails this batch only. The exception is a strict lane's
// image: closing the worker disposes of the ticket that could not be redeemed.
let private takeResult (worker: PalProbe.ChanWorkerSession) strict serial kind value : Result<struct (int * int), string> =
    if kind = Render.readback then takeReadback worker strict serial value
    elif channelReadable worker then Error "unexpected worker data"
    elif kind = Render.image && value > 0 then
        let h = worker.TakeImage value
        if h > 0 then Ok (struct (Render.image, h))
        elif strict then Error "image ticket was not redeemed"
        else Ok (struct (Render.failed, 0))
    elif (kind = Render.failed || kind = Render.completed) && value = 0 then Ok (struct (kind, 0))
    else Error "invalid worker completion"

// Collect the result of the request that sendRequest queued for this lane.
let private finishRender worker link (lane: Lane) : Result<struct (int * int), string> =
    lane.Active <- true
    match awaitCompletion worker link lane lane.Serial with
    | Error reason -> Error reason
    | Ok (struct (kind, backend, value)) ->
        let fault =
            if lane.Strict then
                acceleratedCompletionFault kind backend value (channelReadable worker) (vgpuIsVirglReady ())
            elif backend <> 1 && backend <> 2 then "invalid worker backend"
            else ""
        if fault <> "" then Error fault
        else
            let result = takeResult worker lane.Strict lane.Serial kind value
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
                if lane.Strict && outcome = Render.image && lane.ImageLogs < maxStrictLogs then
                    lane.ImageLogs <- lane.ImageLogs + 1
                    putS "[VGW-GPU] image backend=virgl lane="; putd (int lane.Tag)
                    putS " serial="; putd lane.Serial
                    putS " ticket="; putd value; nl ()
                if lane.Strict && outcome = Render.readback && lane.ReadbackLogs < maxStrictLogs then
                    lane.ReadbackLogs <- lane.ReadbackLogs + 1
                    putS "[VGW-GPU] readback backend=virgl lane="; putd (int lane.Tag)
                    putS " serial="; putd lane.Serial
                    putS " bytes="; putd value; nl ()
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
    | Accelerated of FrozenBuf  // shared like Granted, for one strict lane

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
    | Accelerated elf ->
        if bufFrozenTake elf then elf
        else
            putS "[VGW-GPU] startup failed: no worker image\n"
            noFrozenBuf

// Tell a client that its lane is served from now on. The last word is readyWord3 for
// an installed lane, and the worker's profile word for a strict one. The reply ring
// is empty, so this is false only if the client is gone.
let private sendReady (lane: Lane) (last: int) : bool =
    endpointTrySend4 lane.Replies Render.readyWord0 Render.readyWord1 Render.readyWord2 last = 1

// Announce the lanes of an installed worker. A client that is gone ends its own
// lane and no other. The factory's holder is told last.
let private announce (source: Source) (lanes: Lane[]) : unit =
    match source with
    | Installed (_, issuer) ->
        for lane in lanes do
            if not (sendReady lane Render.readyWord3) then disconnect lane
        if endpointTrySend issuer.Announce Render.factoryServing <> 1 then closeIssuer issuer
        endpointCloseSend issuer.Announce |> ignore
    | _ -> ()

// Wait for the GPU actor to bind virgl. The client may send nothing before it is
// told that the lane is ready, so a readable lane means that it has closed or broken
// that rule. Either one ends the wait. The lane is checked at least once.
let private awaitVirgl (lane: Lane) : Result<unit, string> =
    let deadline = deadlineInMs 5000L<ms>
    let readable = [| false |]
    let mutable virgl = false
    let mutable waiting = true
    while waiting do
        let event =
            Wrap (EndpointReadable lane.Requests, fun _ ->
                readable.[0] <- true
                0)
        syncUntil event (deadlineInMs 20L<ms>) |> ignore
        virgl <- vgpuIsVirglReady ()
        waiting <- not readable.[0] && not virgl && not (deadlinePassed deadline)
    if readable.[0] then Error "client closed or sent before ready"
    elif not virgl then Error "virgl was not ready in time"
    else Ok ()

// Queue both frames of the startup control. The ring is empty and has 16 slots.
let private sendStartup link (lane: Lane) (challenge: int) : bool =
    let message = startupMessage challenge
    RingLink.trySend link (lane.Tag ||| startLane) (Array.zeroCreate<byte> serialBytes) = serialBytes &&
    RingLink.trySend link lane.Tag message = message.Length

// Have the worker open the lane's session on virgl, by the startup control above. This
// uses no serial, so the client's first request is still serial 1. Returns the lane's
// profile word for Render, made here from the two bits in the worker's answer.
let private openAccelerated worker link (lane: Lane) : Result<int, string> =
    let challenge = startupChallenge (bufMe ())
    if lane.Tag <> startupLane then Error "startup on another lane"
    elif challenge = 0 then Error "no startup challenge for this spawn serial"
    else
        lane.Active <- true
        if not (sendStartup link lane challenge) then Error rejected
        else
            match awaitReply worker link lane with
            | Error reason -> Error reason
            | Ok (struct (echo, kind, backend, value)) ->
                // Two frames get one answer. A second one could pass for a later reply.
                match RingLink.tryRecv link with
                | Error reason -> Error reason
                | Ok (Some _) -> Error "more than one startup answer"
                | Ok None ->
                    let fault =
                        acceleratedStartupFault challenge echo kind backend value
                            (channelReadable worker) (vgpuIsVirglReady ())
                    if fault = "" then Ok (Render.profileMarker ||| (echo &&& 3)) else Error fault

// Announce an accelerated lane, once virgl and the worker have both proved ready.
let private announceAccelerated worker link (lane: Lane) : Result<unit, string> =
    match awaitVirgl lane with
    | Error reason -> Error reason
    | Ok () ->
        match openAccelerated worker link lane with
        | Error reason -> Error reason
        | Ok word ->
            if sendReady lane word then
                putS "[VGW-GPU] ready backend=virgl lane="; putd (int lane.Tag); nl ()
                putS "[VGW-GPU] profile="; putd (word - Render.profileMarker); nl ()
                Ok ()
            else Error "client closed before ready"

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
                    | _ ->
                        { Mints = 0L<recvendpoint>; Announce = 0L<sendendpoint>; Accepting = false }
                let lanes =
                    if not issuer.Accepting then wired
                    else
                        let spares = Array.init (maxLanes - wired.Length) (fun i -> spareLane (wired.Length + i))
                        Array.append wired spares
                let m = msgAlloc (int Render.completionBytes)
                match worker.Ring with
                | Some link when m > 0 ->
                    let started =
                        match source with
                        | Accelerated _ -> announceAccelerated worker link wired.[0]
                        | _ ->
                            announce source wired
                            Ok ()
                    match started with
                    | Ok () -> serveLanes worker link (msgPayloadK m) lanes issuer
                    | Error reason -> putS "[VGW-GPU] startup failed: "; putS reason; nl ()
                | _ -> putS "[WIN-GPU] open: no ring or scratch memory\n"
                if m > 0 then msgRelease m
                // Wake the clients before the slower worker teardown.
                closeIssuer issuer
                for lane in lanes do disconnect lane
                worker.Close ()
    // Every other exit retires this process, which closes its lanes.

// announced: the port waits for an announcement, which needs the larger reply ring.
// strict: an announced lane that is accelerated.
let private wireLane announced strict index =
    let struct (requestCtl, submit, requests) = endpointCreate Render.requestRingWords
    let struct (resultCtl, replies, result) =
        endpointCreate (if announced then Render.installedRingWords else Render.completionRingWords)
    let lane =
        newLane index requests replies (if announced then Render.installedReplyWords else Render.completionWords)
    let port =
        if strict then Render.createAccelerated submit result
        elif announced then Render.createInstalled submit result
        else Render.create submit result
    struct (port, { lane with Strict = strict }, requestCtl, resultCtl)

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
        let wired = Array.init count (fun index -> wireLane false false index)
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
    let wired = Array.init fixedLanes (fun index -> wireLane true false index)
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

/// Start a private worker with one lane that only ever renders on virgl. Consumes the
/// caller's grant of the trusted worker ELF. The port takes no submissions until
/// Render.readyForDraw, and then has a Render.acceleratedProfile. If virgl or the
/// worker does not become ready, or a completion breaks the rules above, the lane
/// ends: there is no software fallback.
let startAccelerated (gate: Ring3Gate) (elf: FrozenBuf) : Render.Port option =
    let size = if elf = noFrozenBuf then 0 else bufFrozenLength elf
    if size < 1 || size > maxInstalledImage then
        if elf <> noFrozenBuf then bufFrozenRelease elf
        putS "[VGW-GPU] startup failed: invalid worker image size\n"
        None
    else
        let struct (port, lane, requestCtl, resultCtl) = wireLane true true 0
        let wired = [| struct (port, lane, requestCtl, resultCtl) |]
        let started = launch gate wired (fun child -> if bufFrozenShare elf child then Some (Accelerated elf) else None)
        bufFrozenRelease elf
        if started then Some port
        else
            putS "[VGW-GPU] startup failed: owner unavailable\n"
            None

/// The two lanes of the existing Win32 desktop.
let start gate elf =
    let ports = startLanes gate elf 2
    if ports.Length = 2 then struct (Some ports.[0], Some ports.[1]) else struct (None, None)
