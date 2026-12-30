module VirglWorkerServer

open Rbt.Stdlib
open VirglLeases

// Broker of one VM's VirGL translator. This process owns three things and shares none:
// an accelerated-only render lane, an unprivileged ring-3 translator, and the images that
// the translator presented. The translator has no GPU authority. It can only ask for a
// frame, a lease release or a lane change, while the broker waits for its answer.
//
// The broker checks frames, serials, lengths and ownership. It never looks into a guest's
// command stream or a Render/1 envelope. Any fault ends the broker, and there is no
// fallback: the lane, the leases and both endpoints go with it. The rules for ownership
// and leases are in leases.fs, which holds no image.
//
// Before it serves, the broker may run the trusted workload of probe.fs through the same
// translator and lane. Only the pixels that the lane then reads back prove shader support.

// ---- limits ------------------------------------------------------------------

let private startupLimit = 30000L<ms>
let private exchangeLimit = 10000L<ms>
// The deadline is checked between slices. A step is at most one timer slice of 5 ms.
let private pumpSlice = 256
let private maxPumpSlices = 250000
let private maxCalls = 4096
let private maxImageBytes = 64 * 1024 * 1024
let private maxPayload = 16 * 1024 * 1024
// Proof lines that one broker logs, of each kind.
let private maxImageLogs = 16
let private maxReadbackLogs = 16
let private maxSubmitLogs = 32
let private maxImportLogs = 16
let private maxShareLogs = 16
let private maxLocalLogs = 16
// Bounds of the calibration workload.
let private maxProbeRequests = 128
let private maxProbeBytes = 512 * 1024
let private maxProbeExpected = 4096

// ---- profile -----------------------------------------------------------------
// The lane's provider vouches for the bits in admission.fs, and only the calibration for this.

let private shaderBit = 0x4

// ---- ring messages -----------------------------------------------------------
// Tag, then [epoch, serial, value, payload bytes], then a payload that fits in the slot.
// A longer payload travels beside the slot: to the worker as a kernel snapshot, and from
// it as moved SHM on the channel, under the same tag and words. READY is in admission.fs.

let private tagRequest = 1u
let private tagOpen = 2u
let private tagRender = 3u
let private tagRelease = 4u
let private tagClose = 5u

let private wordBytes = 16
let private maxInline = RingLink.maxData - wordBytes

// Value of a tagRequest message. The translator runs a calibration in a worker of its own.
let private guestRequest = 0u
let private probeRequest = 1u

// Status of a VGW1 reply.
let private statusOk = 0u
let private statusRejected = 1u

// ---- state -------------------------------------------------------------------

// What the lane itself has shown of the calibration workload so far.
type private Probe =
    { Expected: byte[]
      mutable Submits: int     // accepted SUBMITs
      mutable Drawn: int       // render serial of the SUBMIT that wrote the target, or 0
      mutable TargetId: uint32
      mutable TargetGeneration: uint32
      mutable Readbacks: int   // since that SUBMIT
      mutable ReadSerial: int  // render serial of the last of them, or 0
      mutable ReadBytes: int
      mutable LaneExact: bool  // it returned the target with the expected bytes
      mutable ReplyExact: bool } // and so did the READ reply

// One client's state: the calibration and the VM each have a Broker of their own, over
// the same worker, lane and scratch.
type private Broker =
    { Worker: PalProbe.ChanWorkerSession
      Link: RingLink.End
      Lane: Render.Port
      Provider: int            // the lane's profile, which must never change
      Probe: Probe option      // only in the calibration
      Requests: RecvEndpoint
      Replies: SendEndpoint
      Scratch: KPtr            // wordless scratch for one header or record
      Ledger: Ledger
      Images: int[]            // the owned image of each lease slot, or 0
      mutable Served: int      // last serial from the client
      mutable Epoch: uint32
      mutable Sequence: uint32
      mutable Lent: bool       // the worker may use the render lane
      mutable Rendered: uint32 // last render serial of this epoch
      mutable ImageLogs: int   // proof lines logged so far
      mutable ReadbackLogs: int
      mutable SubmitLogs: int
      mutable ImportLogs: int
      mutable ShareLogs: int
      mutable LocalLogs: int }

// One VGW1 request in progress.
type private Exchange =
    { Change: Change           // its serials are the lane's own, from Render.submit
      InEpoch: uint32
      InSequence: uint32
      Limit: Deadline
      mutable Calls: int
      mutable DidOpen: bool
      mutable DidClose: bool
      // For the proof lines.
      mutable ImageSerial: int // serial that made the image of this PRESENT, or 0
      mutable Written: bool }  // an accepted SUBMIT that wrote a target

type private Message =
    { Tag: uint32
      MsgEpoch: uint32
      MsgSerial: uint32
      Value: uint32
      Size: int
      mutable Body: int }      // owned buffer of Size bytes, or 0

let private discard (m: Message) : unit =
    if m.Body > 0 then bufRelease m.Body
    m.Body <- 0

// ---- images ------------------------------------------------------------------

let private dropImage (image: int) : unit =
    bufRelease image
    vgpuReapImages ()

let private clearImage (b: Broker) (slot: int) : unit =
    if b.Images.[slot] > 0 then bufRelease b.Images.[slot]
    b.Images.[slot] <- 0

let private dropLeases (b: Broker) : unit =
    for slot = 0 to maxLeases - 1 do clearImage b slot
    clearLeases b.Ledger
    vgpuReapImages ()

// ---- to the worker -----------------------------------------------------------

// Send one message with the whole grant as payload, which stays owned by the caller. The
// worker has consumed everything before it, so a full ring is a fault too.
let private sendGrant (b: Broker) (tag: uint32) epoch serial value (grant: FrozenBuf) (size: int) : Result<unit, string> =
    let isInline = size <= maxInline
    let message = Array.zeroCreate<byte> (if isInline then wordBytes + size else wordBytes)
    VirglWorkerHost.writeWord message 0 epoch
    VirglWorkerHost.writeWord message 4 serial
    VirglWorkerHost.writeWord message 8 value
    VirglWorkerHost.writeWord message 12 (uint32 size)
    if not isInline then
        if RingLink.trySendFrozen b.Link tag message grant = wordBytes then Ok ()
        else Error "worker ring refused a payload"
    else
        let filled =
            if size = 0 then true
            else
                match bufFrozenBytes grant size with
                | Some payload ->
                    Array.blit payload 0 message wordBytes size
                    true
                | None -> false
        if filled && RingLink.trySend b.Link tag message = message.Length then Ok ()
        else Error "worker ring refused a message"

let private answer (b: Broker) (m: Message) (value: uint32) : Result<unit, string> =
    sendGrant b m.Tag m.MsgEpoch m.MsgSerial value noFrozenBuf 0

// ---- from the worker ---------------------------------------------------------

let private channelEmpty (b: Broker) : bool =
    (OsChan.poll b.Worker.Channel &&& (OsChan.PollReadable ||| OsChan.PollCapPending)) = 0

// Nothing may be waiting here except the one message that the broker asked for. A closed
// or malformed ring does not count as quiet.
let private quiet (b: Broker) : bool = RingLink.ready b.Link 1 = 0 && channelEmpty b

let private clientGone (b: Broker) : bool = endpointSendRoom b.Replies = ENDPOINT_CLOSED

// The one error of PumpUntilPending after which the worker can go on.
let private sliceEnded = "worker step limit reached"

// Run the worker until its next ring message. A message that comes after the deadline, or
// after the client has gone, does not count.
let private pump (b: Broker) (limit: Deadline) : Result<unit, string> =
    let mutable fault = ""
    let mutable slices = 0
    let mutable running = true
    while running do
        match b.Worker.PumpUntilPending pumpSlice with
        | Ok () -> running <- false
        | Error reason ->
            slices <- slices + 1
            if reason <> sliceEnded then fault <- reason
            elif slices >= maxPumpSlices then fault <- "worker used up its steps"
        if fault = "" then
            if deadlinePassed limit then fault <- "worker missed its deadline"
            elif clientGone b then fault <- "client left during an exchange"
        if fault <> "" then running <- false
    if fault = "" then Ok () else Error fault

// Copy moved SHM while the worker is stopped. No mapping of the worker's survives in the
// copy, so it cannot change a payload after it has been checked.
let private snapshot (cap: Shm.ShmCap) (size: int) : int =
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

let private sameWords (a: byte[]) (c: byte[]) : bool =
    let mutable same = a.Length = wordBytes && c.Length = wordBytes
    let mutable i = 0
    while same && i < wordBytes do
        same <- a.[i] = c.[i]
        i <- i + 1
    same

// The payload beside a ring message, as an owned buffer.
let private takeSidecar (b: Broker) (tag: uint32) (words: byte[]) (size: int) : Result<int, string> =
    match OsChan.tryRecvFramedWithCap b.Worker.Channel with
    | Error reason -> Error reason
    | Ok None -> Error "missing worker payload"
    | Ok (Some (channelTag, body, sidecar)) ->
        match sidecar with
        | OsChan.ShmCap cap ->
            let valid =
                channelTag = tag && sameWords body words && Shm.sizeBytes cap >= int64 size && channelEmpty b
            let h = if valid then snapshot cap size else 0
            Shm.release cap
            if not valid then Error "invalid worker payload"
            elif h = 0 then Error "no memory for a worker payload"
            else Ok h
        | OsChan.FrozenBufCap grant ->
            bufFrozenRelease grant
            Error "unexpected frozen buffer"
        | _ -> Error "worker payload without shared memory"

// The payload inside a ring message, as an owned buffer.
let private takeInline (data: byte[]) (size: int) : Result<int, string> =
    if size = 0 then Ok 0
    else
        let h = bufAllocTry size
        if h <= 0 then Error "no memory for a worker message"
        else
            kCopyArrayBytes (bufAtK (bufH h) 0 size) data wordBytes size
            Ok h

// Run the worker for its next message, which the caller must discard.
let private readMessage (b: Broker) (limit: Deadline) : Result<Message, string> =
    match pump b limit with
    | Error reason -> Error reason
    | Ok () ->
        match RingLink.tryRecv b.Link with
        | Error reason -> Error reason
        | Ok None -> Error "missing worker message"
        | Ok (Some (tag, data)) ->
            let claimed = if data.Length >= wordBytes then VirglWorkerHost.readWord data 12 else 0xFFFFFFFFu
            if claimed > uint32 maxPayload then Error "invalid worker message size"
            else
                let size = int claimed
                let isInline = size <= maxInline
                if data.Length <> (if isInline then wordBytes + size else wordBytes) then Error "worker message has a wrong size"
                elif isInline && not (channelEmpty b) then Error "unexpected worker data"
                else
                    match (if isInline then takeInline data size else takeSidecar b tag data size) with
                    | Error reason -> Error reason
                    | Ok body ->
                        let message : Message =
                            { Tag = tag
                              MsgEpoch = VirglWorkerHost.readWord data 0
                              MsgSerial = VirglWorkerHost.readWord data 4
                              Value = VirglWorkerHost.readWord data 8
                              Size = size
                              Body = body }
                        // The worker is synchronous: it waits for an answer before it sends again.
                        if quiet b then Ok message
                        else
                            discard message
                            Error "unsolicited worker message"

// ---- render lane -------------------------------------------------------------

// The lane still belongs to the authenticated provider, with the profile it started with.
let private laneReady (b: Broker) : bool =
    Render.readyForDraw b.Lane && Render.acceleratedReady b.Lane &&
    Render.acceleratedProfile b.Lane = b.Provider && vgpuIsVirglReady ()

// Collect one completion. Render.pending means that the deadline passed first. The result
// of a late completion is released here.
let private collect (lane: Render.Port) (serial: int) (limit: Deadline) : struct (int * int) =
    let struct (firstKind, firstHandle) = Render.tryWait lane serial
    let mutable kind = firstKind
    let mutable handle = firstHandle
    while kind = Render.pending && not (deadlinePassed limit) do
        syncUntil (Render.ready lane) limit |> ignore
        let struct (nextKind, nextHandle) = Render.tryWait lane serial
        kind <- nextKind
        handle <- nextHandle
    if kind <> Render.pending && deadlinePassed limit then
        if handle > 0 then dropImage handle
        struct (Render.pending, 0)
    else struct (kind, handle)

// Only a generic buffer readback has no extent. Pixels of a presented frame would mean
// that a software backend had drawn it.
let private genericReadback (h: int) : bool =
    let size = bufLen h
    size >= 1 && size <= maxPayload && not (vgpuIsImage h) && bufMetaGet h 0 = 0 && bufMetaGet h 1 = 0

// An immutable private copy, or noFrozenBuf. The render host may still hold the original.
let private freezeCopy (h: int) (size: int) : FrozenBuf =
    let copy = bufAllocTry size
    if copy <= 0 then noFrozenBuf
    else
        let frozen = if bufCopy copy 0 h 0 size = size then bufFreeze copy else noFrozenBuf
        if frozen = noFrozenBuf then bufRelease copy
        frozen

// The start of a proof line about one request.
let private putRequest (kind: string) (x: Exchange) : unit =
    putS "[VGW1] "; putS kind
    putS " epoch="; putS (string (int64 x.InEpoch))
    putS " seq="; putS (string (int64 x.InSequence))

// Whether the bytes that read returns by index are the expected ones. The caller has
// checked the length.
let private matches (expected: byte[]) (read: int -> int) : bool =
    let mutable i = 0
    while i < expected.Length && read i = int expected.[i] do i <- i + 1
    i = expected.Length

// Judge a readback of the calibration from the lane's own bytes, before the translator
// sees them.
let private noteReadback (p: Probe) (x: Exchange) (serial: int) (bytes: FrozenBuf) (size: int) : unit =
    if p.Drawn > 0 then
        p.Readbacks <- p.Readbacks + 1
        p.ReadSerial <- serial
        p.ReadBytes <- size
        p.LaneExact <-
            x.Change.Op = opRead && x.Change.InId = p.TargetId && x.Change.InGeneration = p.TargetGeneration &&
            serial > p.Drawn && size = p.Expected.Length &&
            matches p.Expected (fun i -> bufFrozenRd8 bytes (i * 1<bytes>))

let private answerReadback (b: Broker) (x: Exchange) (m: Message) (serial: int) (h: int) : Result<unit, string> =
    let size = bufLen h
    let valid = genericReadback h
    let bytes = if valid then freezeCopy h size else noFrozenBuf
    bufRelease h
    if not valid then Error "render lane returned a presented readback"
    elif bytes = noFrozenBuf then Error "no memory for a readback"
    else
        match b.Probe with
        | Some p -> noteReadback p x serial bytes size
        | None -> ()
        let sent = sendGrant b m.Tag m.MsgEpoch m.MsgSerial 0u bytes size
        bufFrozenRelease bytes
        match sent with
        | Ok () when b.Probe.IsNone && x.Change.Op = opRead && b.ReadbackLogs < maxReadbackLogs ->
            b.ReadbackLogs <- b.ReadbackLogs + 1
            putRequest "readback" x
            putS " serial="; putd serial
            putS " bytes="; putd size; nl ()
        | _ -> ()
        sent

let private answerImage (b: Broker) (x: Exchange) (m: Message) (serial: int) (image: int) : Result<unit, string> =
    if not (acceptsImage x.Change) then
        dropImage image
        Error "image outside a PRESENT"
    else
        let slot = addLease b.Ledger x.Change
        if slot < 0 then
            dropImage image
            Error "no free lease"
        else
            b.Images.[slot] <- image
            x.ImageSerial <- serial
            answer b m (uint32 x.Change.Fresh)

// ---- calls from the worker during an exchange --------------------------------

let private serveOpen (b: Broker) (x: Exchange) (m: Message) : Result<unit, string> =
    if x.Change.Op <> opOpen || x.DidOpen || b.Lent || m.MsgSerial <> 0u || m.Value <> x.Change.InContext ||
       m.Size <> 0 then
        Error "invalid lane open"
    elif not (laneReady b) then Error "render lane is not ready"
    else
        // The translator learns the provider's bits, but never the calibration's verdict.
        let value = VirglAdmission.openAnswer b.Provider
        if VirglAdmission.openProfile value 0 < 0 then Error "invalid lane profile"
        else
            x.DidOpen <- true
            b.Lent <- true
            b.Rendered <- 0u
            answer b m value

let private serveRender (b: Broker) (x: Exchange) (m: Message) : Result<unit, string> =
    if not b.Lent || m.Value <> 0u || m.MsgSerial = 0u || m.MsgSerial <> b.Rendered + 1u ||
       not (Render.validEnvelopeLength m.Size) then Error "invalid render call"
    elif not (laneReady b) then Error "render lane has changed"
    else
        b.Rendered <- m.MsgSerial
        let body = m.Body
        let frame = bufFreeze body
        if frame = noFrozenBuf then Error "render frame could not be frozen"
        else
            m.Body <- 0 // The frozen grant is now the only reference.
            // The lane's own serial goes on across epochs. The envelope does not contain one.
            let serial = Render.submit b.Lane frame
            bufFrozenRelease frame
            if serial = 0 then Error "render lane refused a frame"
            else
                let struct (kind, handle) = collect b.Lane serial x.Limit
                if kind = Render.completed || kind = Render.readback || kind = Render.image then
                    x.Change.Completed <- serial
                if kind = Render.completed then answer b m 0u
                elif kind = Render.readback then answerReadback b x m serial handle
                elif kind = Render.image then answerImage b x m serial handle
                elif kind = Render.pending then Error "render lane missed the deadline"
                else Error "render failed"

let private serveRelease (b: Broker) (x: Exchange) (m: Message) : Result<unit, string> =
    let valid = b.Lent && m.MsgSerial = 0u && m.Size = 0 && m.Value <= 0x7FFFFFFFu
    let slot = if valid then releaseLease b.Ledger x.Change (int m.Value) else -1
    if slot < 0 then Error "invalid lease release"
    else
        clearImage b slot
        vgpuReapImages ()
        answer b m m.Value

// The worker closes the lane with the last context, or when it gives up on any other
// request. The lane itself stays with the broker for the next epoch. A lease dropped here
// was never released, so its track makes commit fail.
let private serveClose (b: Broker) (x: Exchange) (m: Message) : Result<unit, string> =
    if not b.Lent || m.MsgSerial <> 0u || m.Value <> 0u || m.Size <> 0 then Error "invalid lane close"
    else
        dropLeases b
        b.Lent <- false
        x.Change.Fresh <- 0
        x.DidClose <- true
        answer b m 0u

let private serveCall (b: Broker) (x: Exchange) (m: Message) : Result<unit, string> =
    x.Calls <- x.Calls + 1
    if x.Calls > maxCalls then Error "too many worker calls"
    elif deadlinePassed x.Limit then Error "exchange missed its deadline"
    elif m.MsgEpoch <> x.InEpoch then Error "worker call for another epoch"
    elif m.Tag = tagOpen then serveOpen b x m
    elif m.Tag = tagRender then serveRender b x m
    elif m.Tag = tagRelease then serveRelease b x m
    elif m.Tag = tagClose then serveClose b x m
    else Error "unknown worker call"

// Serve the worker's calls until it replies to the request. The caller must discard the reply.
let private converse (b: Broker) (x: Exchange) : Result<Message, string> =
    let mutable result : Result<Message, string> = Error "no reply"
    let mutable running = true
    while running do
        match readMessage b x.Limit with
        | Error reason ->
            result <- Error reason
            running <- false
        | Ok m ->
            if m.Tag = tagRequest then
                result <- Ok m
                running <- false
            else
                let served = serveCall b x m
                discard m
                match served with
                | Ok () -> ()
                | Error reason ->
                    result <- Error reason
                    running <- false
    result

// ---- VGW1 requests -----------------------------------------------------------

// Check a request's header against the open epoch. Returns "" or the fault. The client is
// trusted with the content but not with the order, which protects the epochs.
let private requestFault (b: Broker) (x: Exchange) (payload: int) : string =
    let l = b.Ledger
    let c = x.Change
    let named = c.InId <> 0u && c.InGeneration <> 0u
    let unnamed = c.InId = 0u && c.InGeneration = 0u
    let starting = c.Op = opOpen && l.OpenContexts = 0
    if c.Op < opOpen || c.Op > opImport then "unknown request"
    elif c.InContext = 0u then "request names no context"
    elif starting && (b.Lent || x.InEpoch <= b.Epoch || x.InSequence <> 1u) then "invalid epoch"
    elif not starting &&
         (l.OpenContexts = 0 || x.InEpoch <> b.Epoch || x.InSequence = 0u || x.InSequence <> b.Sequence + 1u) then
        "request out of order"
    elif c.Op = opOpen && not starting && (c.InContext <= l.LastContext || findContext l 0u < 0) then
        "invalid context"
    elif c.Op <> opOpen && findContext l c.InContext < 0 then "request for a closed context"
    elif c.Op = opOpen || c.Op = opSubmit || c.Op = opClose then
        if not unnamed then "request names a resource"
        elif c.Op <> opSubmit && payload <> 0 then "request has a payload"
        else ""
    elif not named then "request names no resource"
    elif c.Op = opAttach then (if payload >= 40 then "" else "short attach")
    elif c.Op = opWrite then (if payload >= 16 then "" else "short write")
    elif payload <> 0 then "request has a payload"
    else ""

// Read and check the header of an immutable request.
let private readRequest (b: Broker) (grant: FrozenBuf) (length: int) : Result<Exchange, string> =
    if length < VirglWorkerHost.headerBytes || length > VirglWorkerHost.maxRequest || bufFrozenLength grant <> length then
        Error "invalid request length"
    elif not (bufFrozenCopyOut grant 0<bytes> b.Scratch (VirglWorkerHost.headerBytes * 1<bytes>)) then
        Error "unreadable request"
    else
        let word (i: int) = uint32 (kRd32 b.Scratch (i * 4<bytes>))
        let x : Exchange =
            { Change = newChange (word 1) (word 4) (word 5) (word 6)
              InEpoch = word 2; InSequence = word 3; Limit = deadlineInMs exchangeLimit
              Calls = 0; DidOpen = false; DidClose = false; ImageSerial = 0; Written = false }
        let payload = length - VirglWorkerHost.headerBytes
        if word 0 <> VirglWorkerHost.magic || word 7 <> uint32 payload then Error "invalid request header"
        else
            let fault = requestFault b x payload
            if fault <> "" then Error fault
            elif x.Change.Op <> opAttach then Ok x
            // Width and height are the fourth and fifth word of the descriptor.
            elif not (bufFrozenCopyOut grant 44<bytes> b.Scratch 8<bytes>) then Error "unreadable request"
            else
                x.Change.InWidth <- kRd32 b.Scratch 0<bytes>
                x.Change.InHeight <- kRd32 b.Scratch 4<bytes>
                Ok x

// Check the image that a successful PRESENT names, and publish its lease.
let private commitImage (b: Broker) (x: Exchange) (body: int) : Result<unit, string> =
    let width = bufRd32 body 40
    let height = bufRd32 body 44
    let slot = findPresented b.Ledger x.Change (bufRd32 body 36)
    if slot < 0 then Error "PRESENT names a wrong image"
    elif not (hasSize b.Ledger x.Change width height) || not (vgpuImageFits b.Images.[slot] width height) then
        Error "PRESENT reports a wrong image size"
    else
        publish b.Ledger x.Change slot
        Ok ()

// The set of the count > 0 targets in a SUBMIT reply, or 0 if any of them is invalid.
let private readTargets (b: Broker) (x: Exchange) (body: int) (count: int) : uint64 =
    let mutable targets = 0UL
    let mutable ok = count <= maxTracks
    let mutable i = 0
    while ok && i < count do
        let at = VirglWorkerHost.replyHeaderBytes + i * 8
        targets <- addTarget b.Ledger x.Change targets (uint32 (bufRd32 body at)) (uint32 (bufRd32 body (at + 4)))
        ok <- targets <> 0UL
        i <- i + 1
    targets

// Commit a success. The worker must have opened the lane for the first context of an
// epoch, closed it for the last one, and left it alone otherwise.
let private commit (b: Broker) (x: Exchange) (body: int) (results: int) : Result<unit, string> =
    let op = x.Change.Op
    let sized =
        if op = opSubmit then results % 8 = 0
        elif op = opRead then results > 0
        elif op = opPresent then results = 12
        else results = 0
    let first = op = opOpen && b.Ledger.OpenContexts = 0
    let last = op = opClose && b.Ledger.OpenContexts = 1
    if not sized then Error "reply has a wrong size"
    elif x.DidOpen <> first || x.DidClose <> last then Error "reply does not match the lane state"
    else
        // A SUBMIT reply has eight bytes for each target that it wrote.
        let written = op = opSubmit && results > 0
        let targets = if written then readTargets b x body (results / 8) else 0UL
        let fault =
            if written && targets = 0UL then "reply does not match the attached resources"
            else applyChange b.Ledger x.Change targets
        if fault <> "" then Error fault
        elif op = opPresent then commitImage b x body
        else
            x.Written <- written
            Ok ()

// Check the worker's reply and apply it. Only a valid success or refusal is passed on.
let private settle (b: Broker) (x: Exchange) (m: Message) : Result<unit, string> =
    let results = m.Size - VirglWorkerHost.replyHeaderBytes
    if m.MsgEpoch <> x.InEpoch || m.MsgSerial <> x.InSequence || m.Value <> 0u then Error "reply to another request"
    elif results < 0 || m.Size > VirglWorkerHost.maxReply then Error "invalid reply length"
    else
        let word i = uint32 (bufRd32 m.Body (i * 4))
        let echoed =
            word 0 = VirglWorkerHost.magic && word 1 = x.Change.Op && word 2 = x.InEpoch && word 3 = x.InSequence &&
            word 4 = x.Change.InContext && word 5 = x.Change.InId && word 6 = x.Change.InGeneration &&
            word 7 = uint32 (m.Size - VirglWorkerHost.headerBytes)
        let status = word 8
        if not echoed then Error "reply has a wrong header"
        elif status = statusOk then commit b x m.Body results
        elif status <> statusRejected || x.Change.Op = opOpen then Error "worker reported a terminal fault"
        // A refusal has no effect, so it may not close the lane either.
        elif results <> 0 || x.DidClose || not (untouched x.Change) then Error "invalid refusal"
        else Ok ()

// ---- client ------------------------------------------------------------------

// Answer the client's current request. The buffer stays owned by the caller.
let private deliver (b: Broker) (kind: int) (value: int) (handle: int) : Result<unit, string> =
    kWr32 b.Scratch 0<bytes> b.Served
    kWr32 b.Scratch 4<bytes> kind
    kWr32 b.Scratch 8<bytes> value
    let client = endpointSenderForRecv b.Requests
    if endpointTrySendRecordBufTo b.Replies client b.Scratch VirglWorkerHost.recordBytes handle = 1 then Ok ()
    else Error "reply was not delivered"

// The start of a proof line about the resource of one request.
let private putResource (kind: string) (x: Exchange) : unit =
    putS "[VGW1] "; putS kind
    putS " epoch="; putS (string (int64 x.InEpoch))
    putS " id="; putS (string (int64 x.Change.InId))
    putS " generation="; putS (string (int64 x.Change.InGeneration))

let private putConsumer (x: Exchange) : unit =
    putS " consumer="; putS (string (int64 x.Change.InContext))
    putS " seq="; putS (string (int64 x.InSequence))

// The line of a PRESENT that proves whose work it shows: a share of another context's, or
// a new image of its own.
let private putProof (kind: string) (x: Exchange) (t: Track) : unit =
    putResource kind x
    putS " producer="; putS (string (int64 t.Producer))
    putS " serial="; putd t.Serial
    putConsumer x
    putS " lease="; putd t.Shows
    putS " width="; putd t.Width
    putS " height="; putd t.Height; nl ()

// Log what a delivered request rendered or imported, and whose work it showed. A refused
// request leaves no line, and nor does a PRESENT that repeats what its context has shown.
let private prove (b: Broker) (x: Exchange) : unit =
    let c = x.Change
    if c.Shown <> 0 && b.ImageLogs < maxImageLogs then
        b.ImageLogs <- b.ImageLogs + 1
        putS "[VGW1] image epoch="; putS (string (int64 x.InEpoch))
        putS " lease="; putd c.Shown
        putS " serial="; putd x.ImageSerial; nl ()
    if x.Written && c.Completed <> 0 && b.SubmitLogs < maxSubmitLogs then
        b.SubmitLogs <- b.SubmitLogs + 1
        putRequest "submit" x
        putS " serial="; putd c.Completed; nl ()
    if c.Imported && b.ImportLogs < maxImportLogs then
        b.ImportLogs <- b.ImportLogs + 1
        putResource "import" x
        putConsumer x; nl ()
    if c.Proof >= 0 then
        let t = b.Ledger.Tracks.[c.Proof]
        if t.Producer = c.InContext then
            if b.LocalLogs < maxLocalLogs then
                b.LocalLogs <- b.LocalLogs + 1
                putProof "local" x t
        elif b.ShareLogs < maxShareLogs then
            b.ShareLogs <- b.ShareLogs + 1
            t.Proven <- t.Proven ||| userBit b.Ledger c.InContext
            putProof "share" x t

// Forward one admitted request, and return its settled reply, which the caller must discard.
let private forward (b: Broker) (x: Exchange) (grant: FrozenBuf) (length: int) : Result<Message, string> =
    if not (laneReady b) then Error "render lane changed between requests"
    elif not (quiet b) then Error "worker broke the silence between requests"
    else
        b.Epoch <- x.InEpoch
        b.Sequence <- x.InSequence
        let mode = if b.Probe.IsSome then probeRequest else guestRequest
        match sendGrant b tagRequest x.InEpoch x.InSequence mode grant length with
        | Error reason -> Error reason
        | Ok () ->
            match converse b x with
            | Error reason -> Error reason
            | Ok reply ->
                match settle b x reply with
                | Ok () -> Ok reply
                | Error reason ->
                    discard reply
                    Error reason

// Forward one admitted request of the client, and deliver its reply.
let private runExchange (b: Broker) (x: Exchange) (grant: FrozenBuf) (length: int) : Result<unit, string> =
    match forward b x grant length with
    | Error reason -> Error reason
    | Ok reply ->
        let result = deliver b VirglWorkerHost.replyKind reply.Size reply.Body
        discard reply
        match result with
        | Ok () -> prove b x
        | Error _ -> ()
        result

let private serveExchange (b: Broker) (length: int) (h: int) : Result<unit, string> =
    let grant = bufFrozenReceive b.Requests h
    let result =
        match readRequest b grant length with
        | Error reason -> Error reason
        | Ok x -> runExchange b x grant length
    bufFrozenRelease grant
    result

let private serveImage (b: Broker) (id: int) : Result<unit, string> =
    let slot = findPublished b.Ledger id
    if slot >= 0 then deliver b VirglWorkerHost.imageKind id b.Images.[slot]
    else deliver b VirglWorkerHost.missingKind id 0

let private requestReady = 1
let private laneChanged = 2

// Ready for a request or the client's end, or for the end of the render lane.
let private nextEvent (requests: RecvEndpoint) (lane: Render.Port) =
    Choose (Wrap (EndpointReadable requests, fun _ -> requestReady),
            Wrap (Render.ready lane, fun _ -> laneChanged))

// Serve until the client closes its port between two requests, which is the only Ok.
let private serve (b: Broker) : Result<unit, string> =
    let mutable result : Result<unit, string> = Ok ()
    let mutable running = true
    while running do
        // No frame is outstanding here, so the lane has nothing to say but that it ended.
        let served =
            if sync (nextEvent b.Requests b.Lane) 0 <> requestReady then Error "render lane ended"
            else
                let struct (tag, value, h, serial) = endpointTryRecv4 b.Requests
                if tag = ENDPOINT_CLOSED then
                    running <- false
                    Ok ()
                elif b.Served = 2147483647 || serial <> b.Served + 1 then Error "client request out of order"
                else
                    b.Served <- serial
                    if tag = VirglWorkerHost.exchangeTag then serveExchange b value h
                    elif tag = VirglWorkerHost.imageTag && h = 0 then serveImage b value
                    else Error "unknown client request"
        match served with
        | Ok () -> ()
        | Error _ ->
            result <- served
            running <- false
    result

// ---- calibration -------------------------------------------------------------
// Runs the trusted workload in an epoch of its own, before the client may send anything.
// It passes only if every request succeeds and the lane reads back the expected pixels. A
// refusal or wrong pixels cost the shader bit alone. Any other fault ends the broker.

let private validWorkload (requests: byte[][]) (expected: byte[]) : bool =
    let mutable total = 0
    let mutable ok =
        requests.Length >= 2 && requests.Length <= maxProbeRequests &&
        expected.Length >= 1 && expected.Length <= maxProbeExpected
    let mutable i = 0
    while ok && i < requests.Length do
        ok <- requests.[i].Length <= maxProbeBytes - total
        total <- total + requests.[i].Length
        i <- i + 1
    ok

// Find the one target that a SUBMIT has just written. Render serials never repeat, so the
// ledger names it. Without exactly one of the expected size, nothing is drawn.
let private noteSubmit (b: Broker) (p: Probe) (x: Exchange) : unit =
    let serial = x.Change.Completed
    p.Submits <- p.Submits + 1
    if x.Written && serial > 0 then
        let mutable written = 0
        let mutable sized = false
        for t in b.Ledger.Tracks do
            if t.Users <> 0UL && t.Serial = serial then
                written <- written + 1
                sized <- t.Width * t.Height * 4 = p.Expected.Length
                p.TargetId <- t.Id
                p.TargetGeneration <- t.Generation
        if written = 1 && sized then p.Drawn <- serial

// Run one request. Ok false means that the translator refused it.
let private runProbe (b: Broker) (p: Probe) (request: byte[]) (limit: Deadline) : Result<bool, string> =
    let grant = VirglWorkerHost.freeze request
    if grant = noFrozenBuf then Error "no memory for a calibration request"
    else
        let result =
            match readRequest b grant request.Length with
            | Error reason -> Error reason
            | Ok admitted ->
                let x : Exchange = { admitted with Limit = deadlineEarliest limit admitted.Limit }
                match forward b x grant request.Length with
                | Error reason -> Error reason
                | Ok reply ->
                    let accepted = uint32 (bufRd32 reply.Body VirglWorkerHost.headerBytes) = statusOk
                    if accepted && x.Change.Op = opSubmit then noteSubmit b p x
                    elif accepted && x.Change.Op = opRead then
                        p.ReplyExact <-
                            reply.Size = VirglWorkerHost.replyHeaderBytes + p.Expected.Length &&
                            matches p.Expected (fun i -> bufRd8 reply.Body (VirglWorkerHost.replyHeaderBytes + i))
                    discard reply
                    Ok accepted
        bufFrozenRelease grant
        result

// The epoch has ended, and left no context, resource or lease behind.
let private retired (b: Broker) : bool =
    not b.Lent && b.Ledger.OpenContexts = 0 &&
    not (Array.exists (fun (t: Track) -> t.Users <> 0UL) b.Ledger.Tracks) &&
    not (Array.exists (fun (image: int) -> image <> 0) b.Images)

// Returns whether the workload passed. An Error is final for the broker.
let private calibrate (b: Broker) (p: Probe) (limit: Deadline) : Result<bool, string> =
    let requests = VirglProbe.requests ()
    if not (validWorkload requests p.Expected) then Error "invalid calibration workload"
    else
        let last = requests.Length - 1
        let mutable fault = ""
        let mutable accepted = true
        let mutable i = 0
        while fault = "" && accepted && i < last do
            match runProbe b p requests.[i] limit with
            | Error reason -> fault <- reason
            | Ok ok -> accepted <- ok
            i <- i + 1
        if fault <> "" then Error fault
        else
            // The last request is the CLOSE. After a refusal it follows at once, so it
            // takes the next sequence number.
            let close = Array.sub requests.[last] 0 requests.[last].Length
            if close.Length >= VirglWorkerHost.headerBytes then VirglWorkerHost.writeWord close 12 (b.Sequence + 1u)
            match runProbe b p close limit with
            | Error reason -> Error reason
            | Ok closed ->
                if not closed || not (retired b) then Error "calibration did not close cleanly"
                else
                    let passed =
                        accepted && p.Submits = 1 && p.Drawn > 0 && p.Readbacks = 1 && p.LaneExact && p.ReplyExact
                    putS "[VGW1] probe submit="; putd p.Drawn
                    putS " readback="; putd p.ReadSerial
                    putS " bytes="; putd p.ReadBytes
                    putS (if passed then " result=pass\n" else " result=unsupported\n")
                    Ok passed

// The profile to announce: the provider's bits, and the shader bit once it is proven.
let private proveProfile (create: Probe option -> Broker) (provider: int) (limit: Deadline) : Result<int, string> =
    if provider &&& VirglAdmission.providerDescriptors = 0 then Ok provider
    else
        let p : Probe =
            { Expected = VirglProbe.expected (); Submits = 0; Drawn = 0; TargetId = 0u; TargetGeneration = 0u
              Readbacks = 0; ReadSerial = 0; ReadBytes = 0; LaneExact = false; ReplyExact = false }
        let b = create (Some p)
        let result = calibrate b p limit
        dropLeases b
        match result with
        | Error reason -> Error reason
        | Ok passed -> Ok (if passed then provider ||| shaderBit else provider)

// ---- startup -----------------------------------------------------------------

// Wait for the lane's accelerated-only host to announce that virgl is bound, and return
// the profile that it has proved. The client may not send before it is told to, so its
// ring is readable only once it has gone.
let private awaitLane (requests: RecvEndpoint) (lane: Render.Port) (limit: Deadline) : Result<int, string> =
    let mutable gone = false
    let mutable ready = Render.readyForDraw lane
    while not ready && not gone && not lane.Closed && not (deadlinePassed limit) do
        gone <- syncUntil (nextEvent requests lane) limit = requestReady
        ready <- Render.readyForDraw lane
    if gone then Error "client left before the broker was ready"
    elif not ready then Error "render lane did not become ready"
    elif not (vgpuIsVirglReady ()) then Error "virgl is not ready"
    elif not (Render.acceleratedReady lane) then Error "render lane has no authenticated provider"
    else
        let provider = Render.acceleratedProfile lane
        if not (VirglAdmission.isProvider provider) || not (HvGpuVirgl.isValidWorkerProfile provider) then
            Error "render lane has an unknown profile"
        else Ok provider

// The translator's first message is READY, which has no answer.
let private awaitTranslator (b: Broker) (limit: Deadline) : Result<unit, string> =
    match readMessage b limit with
    | Error reason -> Error reason
    | Ok m ->
        let valid = VirglAdmission.isReady m.Tag m.MsgEpoch m.MsgSerial m.Value m.Size
        discard m
        if not valid then Error "invalid translator handshake"
        elif not (laneReady b) then Error "render lane ended during startup"
        else Ok ()

let private announce (b: Broker) (profile: int) : Result<unit, string> =
    if not (HvGpuVirgl.isValidWorkerProfile profile) then Error "invalid worker profile"
    elif not (laneReady b) then Error "render lane ended during startup"
    else
        let sent =
            endpointTrySend4 b.Replies VirglWorkerHost.servingWord0 VirglWorkerHost.servingWord1
                VirglWorkerHost.servingWord2 (VirglWorkerHost.servingWord3 ||| profile)
        if sent = 1 then
            putS "[VGW1] profile flags="; putd profile; nl ()
            putS "[VGW1] ready\n"
            Ok ()
        else Error "client left before the broker was ready"

let private runBroker (create: Probe option -> Broker) (provider: int) (limit: Deadline) : Result<unit, string> =
    let b = create None
    let result =
        match awaitTranslator b limit with
        | Error reason -> Error reason
        | Ok () ->
            match proveProfile create provider limit with
            | Error reason -> Error reason
            | Ok profile ->
                match announce b profile with
                | Error reason -> Error reason
                | Ok () -> serve b
    dropLeases b
    result

// Fail the client and end the lane. Idempotent. Closing Requests drops a queued grant.
let private disconnect (requests: RecvEndpoint) (replies: SendEndpoint) (lane: Render.Port) : unit =
    endpointCloseRecv requests |> ignore
    endpointCloseSend replies |> ignore
    Render.close lane

let private runWorker gate (elf: byte[]) (requests: RecvEndpoint) (replies: SendEndpoint) (lane: Render.Port) (provider: int)
                      (limit: Deadline) : Result<unit, string> =
    match PalProbe.openVirglWorker gate elf 65536 with
    | Error reason -> Error reason
    | Ok worker ->
        let scratch = msgAlloc VirglWorkerHost.headerBytes
        let result =
            match worker.Ring with
            | Some link when scratch > 0 ->
                let create (probe: Probe option) : Broker =
                    { Worker = worker; Link = link; Lane = lane; Provider = provider; Probe = probe
                      Requests = requests; Replies = replies
                      Scratch = msgPayloadK scratch; Ledger = newLedger ()
                      Images = Array.zeroCreate<int> maxLeases; Served = 0
                      Epoch = 0u; Sequence = 0u; Lent = false; Rendered = 0u
                      ImageLogs = 0; ReadbackLogs = 0; SubmitLogs = 0; ImportLogs = 0; ShareLogs = 0
                      LocalLogs = 0 }
                runBroker create provider limit
            | _ -> Error "no ring or scratch memory"
        if scratch > 0 then msgRelease scratch
        // Wake the client before the slower worker teardown.
        disconnect requests replies lane
        worker.Close ()
        result

// A reason may quote the worker's fault state, but never at length.
let private report (result: Result<unit, string>) : unit =
    match result with
    | Ok () -> putS "[VGW1] retired\n"
    | Error reason ->
        putS "[VGW1] fault: "
        putS (if reason.Length > 160 then reason.Substring(0, 160) else reason)
        nl ()
        putS "[VGW1] failed\n"

let private run (gate, image: FrozenBuf, lane: Render.Port, requests: RecvEndpoint, replies: SendEndpoint) =
    bufCapStrict ()
    let limit = deadlineInMs startupLimit
    let held = bufFrozenTake image
    let bytes = if held then bufFrozenBytes image (bufFrozenLength image) else None
    if held then bufFrozenRelease image
    let result =
        match bytes with
        | None -> Error "invalid translator image"
        | Some elf ->
            match awaitLane requests lane limit with
            | Error reason -> Error reason
            | Ok provider -> runWorker gate elf requests replies lane provider limit
    disconnect requests replies lane
    report result

// ---- composer ----------------------------------------------------------------

/// Start the broker of one VM. lane must come from GpuWorkerHost.startAccelerated. image is
/// the caller's grant of the translator's ELF. Both are consumed, even on failure: the
/// caller must neither use nor release them again.
///
/// In a process this blocks until the lane and the translator have both proved ready and any
/// calibration has ended, and returns None if they have not in time. The boot context cannot
/// block, and nothing else runs before it ends. There the port comes back unproven:
/// VirglWorkerHost.ready stays false, and no exchange starts, until then. Its later owner
/// waits for them with VirglWorkerHost.awaitServingOrCancel.
let start (gate: Ring3Gate) (image: FrozenBuf) (lane: Render.Port) : VirglWorkerHost.Port option =
    let size = if image = noFrozenBuf then 0 else bufFrozenLength image
    if size < 1 || size > maxImageBytes || lane.Closed then
        bufFrozenRelease image
        Render.close lane
        putS "[VGW1] fault: invalid start\n[VGW1] failed\n"
        None
    else
        let struct (requestCtl, submit, requests) = endpointCreate VirglWorkerHost.ringWords
        let struct (replyCtl, replies, result) = endpointCreate VirglWorkerHost.ringWords
        let wire child =
            let rx = endpointMoveRecv requests child false
            let tx = endpointMoveSend replies child false
            if int64 rx = 0L || int64 tx = 0L || not (bufFrozenShare image child) then None
            else
                match Render.move child false lane with
                | None -> None
                | Some moved -> Some (gate, image, moved, rx, tx)
        let owner = spawnWithEndpointWiring "virgl-worker" 0 (heapSize 805306368L<bytes>) 524288L<bytes> wire run
        // The child takes its own share of the image, so the caller's grant ends here.
        bufFrozenRelease image
        // After a move this closes nothing, but the caller's port is spent either way.
        Render.close lane
        if int64 owner = 0L then
            endpointRevoke requestCtl |> ignore
            endpointRevoke replyCtl |> ignore
            putS "[VGW1] fault: broker unavailable\n[VGW1] failed\n"
            None
        else
            let port = VirglWorkerHost.create submit result requestCtl replyCtl
            if getMyPid () = 0 then Some port
            elif VirglWorkerHost.awaitServing port (deadlineInMs VirglWorkerHost.startupLimit) then Some port
            else
                VirglWorkerHost.revoke port
                None
