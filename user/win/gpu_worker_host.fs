module GpuWorkerHost

open Rbt.Stdlib

// One ring-3 GPU worker serves up to eight independent render lanes. The host
// runs one batch at a time and holds at most one undelivered completion per
// lane, so a client that stops reading delays only itself.

let maxLanes = 8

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
      mutable Serial: int  // last request accepted
      mutable Owed: bool   // Kind and Handle have not been delivered yet
      mutable Kind: int
      mutable Handle: int }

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
                if backend = 2 then putS "[WIN-GPU] backend=virgl\n"
                else putS "[WIN-GPU] backend=software\n"
            | Ok _ ->
                putS "[WIN-GPU] render failed lane="; putd (int lane.Tag)
                putS " serial="; putd lane.Serial; nl ()
            | Error _ -> ()
            result

let private closeSession worker link (lane: Lane) : Result<unit, string> =
    if not lane.Active then Ok ()
    else
        lane.Active <- false
        // A close message carries serial 0 and nothing else.
        if RingLink.trySend link (lane.Tag ||| closeLane) (Array.zeroCreate serialBytes) <> serialBytes then Error rejected
        else
            match awaitCompletion worker link lane 0 with
            | Error reason -> Error reason
            | Ok (struct (kind, _, value)) ->
                if kind = Render.completed && value = 0 && not (channelReadable worker) then Ok ()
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
        if tag = NOT_READY then Ok true
        elif tag <> Render.requestTag || serial <> lane.Serial + 1 then Ok false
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

// Choose tries its first event first, so rotate which lane comes first.
let private nextLane (lanes: Lane[]) first =
    let mutable ready = Never
    for i = lanes.Length - 1 downto 0 do
        let index = (first + i) % lanes.Length
        ready <- Choose (Wrap (laneReady lanes.[index], fun _ -> index), ready)
    sync ready 0

let private serveLanes worker link scratch (lanes: Lane[]) =
    let mutable live = lanes.Length
    let mutable first = 0
    let mutable fault = ""
    while live > 0 && fault = "" do
        let index = nextLane lanes first
        let lane = lanes.[index]
        first <- (index + 1) % lanes.Length
        match serve worker link scratch lane with
        | Error reason -> fault <- reason
        | Ok true -> ()
        | Ok false ->
            disconnect lane
            live <- live - 1
            // Closing the worker itself ends the last session.
            if live > 0 then
                match closeSession worker link lane with
                | Error reason -> fault <- reason
                | Ok () -> ()
    if fault <> "" then
        putS "[WIN-GPU] channel: "; putS fault; nl ()

// Where the worker process gets its image.
type private Source =
    | Granted of FrozenBuf      // shared with this process when it was spawned
    | Installed of RecvEndpoint // sent later by the provider, at most once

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
    | Installed provision -> receiveInstalled provision

// Tell the client of an installed worker that its lane is served from now on. The
// reply ring is empty, so this fails only if the client is gone.
let private announce (source: Source) (lanes: Lane[]) : bool =
    match source with
    | Granted _ -> true
    | Installed _ ->
        endpointTrySend4 lanes.[0].Replies Render.readyWord0 Render.readyWord1 Render.readyWord2 Render.readyWord3 = 1

let private run (gate, source, lanes: Lane[]) =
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
                let m = msgAlloc (int Render.completionBytes)
                match worker.Ring with
                | Some link when m > 0 ->
                    if announce source lanes then serveLanes worker link (msgPayloadK m) lanes
                | _ -> putS "[WIN-GPU] open: no ring or scratch memory\n"
                if m > 0 then msgRelease m
                // Wake the clients before the slower worker teardown.
                for lane in lanes do disconnect lane
                worker.Close ()
    // Every other exit retires this process, which closes its lanes.

let private wireLane installed index =
    let struct (requestCtl, submit, requests) = endpointCreate Render.requestRingWords
    let struct (resultCtl, replies, result) =
        endpointCreate (if installed then Render.installedRingWords else Render.completionRingWords)
    let lane : Lane =
        { Tag = uint32 (index + 1); Requests = requests; Replies = replies
          ReplyWords = (if installed then Render.installedReplyWords else Render.completionWords)
          Open = true; Active = false; Serial = 0; Owed = false; Kind = Render.failed; Handle = 0 }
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

/// Start the owner of one lane whose worker image comes later. Returns the send end
/// for the trusted provider, which sends the image once with
/// bufFrozenSend4 tx 1 0 image 0, or closes it to start nothing. The port takes no
/// submissions until Render.readyForDraw. Returns a zero endpoint and None on failure.
let startInstalled gate : struct (SendEndpoint * Render.Port option) =
    let struct (provisionCtl, provider, provision) = endpointCreate provisionRingWords
    let wired = Array.init 1 (fun index -> wireLane true index)
    let bind child =
        let moved = endpointMoveRecv provision child false
        if int64 moved = 0L then None else Some (Installed moved)
    if launch gate wired bind then
        let struct (port, _, _, _) = wired.[0]
        struct (provider, Some port)
    else
        endpointRevoke provisionCtl |> ignore
        struct (0L<sendendpoint>, None)

/// The two lanes of the existing Win32 desktop.
let start gate elf =
    let ports = startLanes gate elf 2
    if ports.Length = 2 then struct (Some ports.[0], Some ports.[1]) else struct (None, None)
