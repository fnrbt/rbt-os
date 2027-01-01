module Render

// Client side of one render lane. A lane is a pair of endpoints with a single
// owner at each end, so neither side names a caller on the wire. Submissions
// carry contiguous serials from 1, and completions return in that order.

// Completion kinds. A readback or image comes with a buffer handle that the
// caller of wait owns. pending is only returned by tryWait.
let failed = 0
let readback = 1
let image = 2
let completed = 3
let pending = -1

// Wire format, shared with the worker host.
//   request:    requestTag, byte length, frozen grant, serial
//   completion: 8-byte record of serial and kind, with the buffer attached
let requestTag = 1
let completionBytes = 8<bytes>
// A buffer attaches only to an empty ring. This ring holds one completion, so
// room for these words means that it is empty.
let completionWords = 3
let requestRingWords = 256
let completionRingWords = 128
let completionEmptyWords = 127

// An installed worker announces itself once with these four words, before any
// completion. They need a larger reply ring. The host waits for all of its room
// before a completion with a buffer, while bufferless deferred completions stream freely.
let installedRingWords = 128
let installedReplyWords = 127
let readyWord0 = 0x52445931
let readyWord1 = 0x47505557
let readyWord2 = 0x494E5354
let readyWord3 = 1

// The host of a strict accelerated worker sends a profile word in place of readyWord3.
// It is local to this announcement: the worker's ring never carries it. The two low
// bits are the profile that the worker verified on the lane's own virgl session:
//   bit 0: stencil
//   bit 1: at least 24 descriptors
let profileMarker = 0x56504700

/// True for exactly the four words that carry a profile.
let validProfileWord (word: int) : bool = word >= profileMarker && word <= profileMarker + 3

// Port.Profile is one of the first two, or the profile word of a strict lane that
// was announced. None of these three is a valid profile word.
let ordinaryProfile = 0
let strictPending = 1
let refusedProfile = -1

/// The new Port.Profile of a lane that waits for its announcement and received these
/// four words, or refusedProfile. Neither mode accepts the other's fourth word.
let announcedProfile (profile: int) (a: int) (b: int) (c: int) (d: int) : int =
    if a <> readyWord0 || b <> readyWord1 || c <> readyWord2 then refusedProfile
    elif profile = ordinaryProfile && d = readyWord3 then ordinaryProfile
    elif profile = strictPending && validProfileWord d then d
    else refusedProfile

// Submissions whose results the caller has not collected yet.
let maxOutstanding = 32
let private free = -2

/// Largest width or height of presented pixels, as in the render provider.
let maxReadbackExtent = 16384

/// True if a readback is a presented frame of exactly this shape. The worker host
/// stores the width and height of presented pixels in metadata words 0 and 1. They
/// stay zero for a generic buffer readback, which is therefore never a frame.
let readbackFits handle width height : bool =
    width > 0 && width <= maxReadbackExtent && height > 0 && height <= maxReadbackExtent &&
    bufMetaGet handle 0 = width && bufMetaGet handle 1 = height &&
    int64 (bufLen handle) = int64 width * int64 height * 4L

/// Local state for one owner. Slots are indexed by serial modulo maxOutstanding.
type Port =
    { Submit: SendEndpoint
      Result: RecvEndpoint
      Kinds: int[]
      Handles: int[]
      mutable Next: int     // serial of the next submission
      mutable Received: int // last serial with a completion
      mutable Ready: bool   // false until an installed or strict worker announces itself
      mutable Profile: int  // ordinaryProfile, strictPending or a valid profile word
      mutable Closed: bool }

// Smallest and largest framed envelope; the contents are opaque here. The largest
// is RingLink.maxFrozenSidecar, which is compiled after this file.
let private minEnvelope = 28
let maxEnvelope = 0x1000000
let validEnvelopeLength length = length >= minEnvelope && length <= maxEnvelope && length % 4 = 0

let private portFrom isReady profile next submit result =
    { Submit = submit; Result = result
      Kinds = Array.create maxOutstanding free; Handles = Array.create maxOutstanding 0
      Next = next; Received = next - 1; Ready = isReady; Profile = profile; Closed = false }

let create submit result = portFrom true ordinaryProfile 1 submit result

/// A lane whose worker is not running yet. It takes no submissions until then.
let createInstalled submit result = portFrom false ordinaryProfile 1 submit result

/// As createInstalled, for the client ends of a strict accelerated lane. Only an
/// announcement with a valid profile word makes it ready.
let createAccelerated submit result = portFrom false strictPending 1 submit result

let private settle (port: Port) kind handle =
    let serial = port.Received + 1
    port.Received <- serial
    port.Kinds.[serial % maxOutstanding] <- kind
    port.Handles.[serial % maxOutstanding] <- handle

// Every outstanding submission fails. Results already received stay available.
let private disconnect (port: Port) =
    if not port.Closed then
        port.Closed <- true
        endpointCloseSend port.Submit |> ignore
        endpointCloseRecv port.Result |> ignore
    while port.Received < port.Next - 1 do settle port failed 0

/// True if the lane takes submissions. An ordinary lane does until it closes. For
/// an installed or strict worker this collects its announcement, without blocking;
/// after a false result, wait on ready unless the lane is Closed. Anything else in
/// the ring, or a worker that ended before serving, closes the lane.
let readyForDraw (port: Port) : bool =
    if not port.Ready && not port.Closed then
        let struct (a, b, c, d) = endpointTryRecv4 port.Result
        let profile = announcedProfile port.Profile a b c d
        if profile <> refusedProfile then
            port.Profile <- profile
            port.Ready <- true
        elif a <> NOT_READY then disconnect port
    port.Ready && not port.Closed

/// True if this is a strict accelerated lane that was announced and is not Closed, even
/// if its profile has neither bit. This does not collect the announcement itself, so it
/// is false until readyForDraw has returned true.
let acceleratedReady (port: Port) : bool =
    port.Ready && not port.Closed && validProfileWord port.Profile

/// The profile of a strict accelerated lane: bit 0 for stencil, bit 1 for at least 24
/// descriptors. It is 0 unless acceleratedReady, which tells that from a zero profile.
let acceleratedProfile (port: Port) : int =
    if acceleratedReady port then port.Profile - profileMarker else 0

/// Move an idle lane to a child. With onward, the child may move it again. After
/// success the caller's port of a strict lane is Closed, and reports no profile.
let move child onward (port: Port) =
    if port.Closed || Array.exists (fun kind -> kind <> free) port.Kinds then None
    else
        let tx = endpointMoveSend port.Submit child onward
        let first = endpointMoveRecv port.Result child onward
        // A ring with words in it cannot move. The announcement may arrive at any
        // time, but only once, so collect it here and the second attempt is final.
        let rx =
            if int64 first = 0L && not port.Ready && readyForDraw port then
                endpointMoveRecv port.Result child onward
            else first
        // Read Ready and Profile only now: the attempt above may have set both.
        if int64 tx <> 0L && int64 rx <> 0L then
            let moved = portFrom port.Ready port.Profile port.Next tx rx
            // Only mark a strict source, after the copy: its endpoints now belong to
            // the child, so disconnect must not close them. An idle lane has no
            // outstanding submission to settle.
            if port.Profile <> ordinaryProfile then port.Closed <- true
            Some moved
        else None

/// Queue a frozen envelope, which stays owned by the caller. Returns its serial,
/// or 0 if it is invalid, the lane is closed or not ready for drawing, or too
/// many are outstanding.
let submit (port: Port) (commands: FrozenBuf) : int =
    let serial = port.Next
    let slot = serial % maxOutstanding
    let length = bufFrozenLength commands
    if not (readyForDraw port) || serial = 2147483647 || port.Kinds.[slot] <> free || not (validEnvelopeLength length) then 0
    elif not (bufFrozenSend4 port.Submit requestTag length commands serial) then 0
    else
        port.Kinds.[slot] <- pending
        port.Next <- serial + 1
        serial

// Take one completion, or return false if there is none yet.
let private receive (port: Port) =
    let length = endpointTryRecv port.Result
    if length = NOT_READY then false
    else
        if length <> int completionBytes || port.Received = port.Next - 1 then disconnect port
        else
            // Without a message, a null body still consumes the record and its
            // buffer. The order identifies the submission that then fails.
            let m = msgAlloc (int completionBytes)
            let body = if m > 0 then msgPayloadK m else kptrNull
            let struct (status, handle) = endpointReadRecordBuf port.Result body completionBytes
            let copied = status = 1 && m > 0
            let serial = if copied then kRd32 body 0<bytes> else 0
            let kind = if copied then kRd32 body 4<bytes> else failed
            if m > 0 then msgRelease m
            let valid =
                if kind = readback || kind = image then handle > 0
                else kind = completed && handle = 0
            if not valid && handle > 0 then bufRelease handle
            if status = ENDPOINT_CLOSED then disconnect port
            elif copied && serial <> port.Received + 1 then
                if valid && handle > 0 then bufRelease handle
                disconnect port
            elif valid then settle port kind handle
            else settle port failed 0
        true

/// Collect a completion without blocking. Returns the kind and a buffer handle
/// or 0. Each serial is collected once; an unknown one reports failure.
let tryWait (port: Port) serial : struct (int * int) =
    let slot = serial % maxOutstanding
    if serial <= 0 || serial >= port.Next || serial < port.Next - maxOutstanding || port.Kinds.[slot] = free then
        struct (failed, 0)
    else
        while port.Kinds.[slot] = pending && receive port do ()
        let kind = port.Kinds.[slot]
        if kind = pending then struct (pending, 0)
        else
            let handle = port.Handles.[slot]
            port.Kinds.[slot] <- free
            port.Handles.[slot] <- 0
            struct (kind, handle)

/// Ready when tryWait can make progress after it returned pending, or readyForDraw
/// after it returned false.
let ready (port: Port) = EndpointReadable port.Result

/// Block until a submission completes or the lane disconnects.
let wait (port: Port) serial : struct (int * int) =
    let struct (firstKind, firstHandle) = tryWait port serial
    let mutable kind = firstKind
    let mutable handle = firstHandle
    while kind = pending do
        sync (ready port) 0 |> ignore
        let struct (nextKind, nextHandle) = tryWait port serial
        kind <- nextKind
        handle <- nextHandle
    struct (kind, handle)

/// Close the lane and release every result that was not collected.
let close (port: Port) =
    disconnect port
    for slot = 0 to maxOutstanding - 1 do
        if port.Handles.[slot] > 0 then bufRelease port.Handles.[slot]
        port.Handles.[slot] <- 0
        port.Kinds.[slot] <- free

// ---- deferred batches: submissions that nobody waits for ---------------------
//
// The owner of a lane may go on without the result of a batch that returns
// nothing. Such a batch must complete with no buffer; anything else retires the
// lane, because later batches may depend on it. Before a submission whose result
// it does wait for, the owner drains the queue, so results keep their order.

/// Bytes that bufAllocTry may hold for the deferred envelopes whose results are not
/// collected. Its contiguous runs are whole powers of two pages. An envelope over
/// 2 MiB is therefore charged the whole budget, and is the only one queued. Only that
/// one can fall back to a scatter list, whose single list page comes on top: at most
/// one page per lane, which the IPC quota charges separately.
let deferredBudget = 0x1000000

/// Bookkeeping over one lane. The deferred batches are always the newest Queued
/// serials of the lane: any other submission finds the queue drained, and its
/// result is collected before the next one.
type Deferred =
    { Lane: Port
      Charges: int[]       // indexed as in Port
      mutable Queued: int
      mutable Charged: int }

let createDeferred (port: Port) : Deferred =
    { Lane = port; Charges = Array.create maxOutstanding 0; Queued = 0; Charged = 0 }

/// What an envelope of this length costs the budget: the allocator's full run.
let deferredCharge (length: int) : int = (1 <<< bufOrderOf ((length + 4095) / 4096)) * 4096

/// admits for a charge already computed, as in a loop.
let admitsCharge (queue: Deferred) (charge: int) : bool =
    queue.Queued < maxOutstanding && queue.Charged + charge <= deferredBudget

/// True if a batch of this length may be queued now. The whole deferredBudget
/// fits only a drained queue, since every envelope is charged at least a page.
let admits (queue: Deferred) (length: int) : bool = admitsCharge queue (deferredCharge length)

/// Close the lane for good, and release everything outstanding on it.
let retire (queue: Deferred) : unit =
    close queue.Lane
    queue.Queued <- 0
    queue.Charged <- 0

/// Collect the results that are ready, oldest first, without blocking. Returns
/// false once the lane has ended. Failure of any deferred batch ends it.
let reap (queue: Deferred) : bool =
    let mutable more = true
    while more && queue.Queued > 0 do
        let serial = queue.Lane.Next - queue.Queued
        let struct (kind, handle) = tryWait queue.Lane serial
        if kind = pending then more <- false
        elif kind = completed then
            queue.Queued <- queue.Queued - 1
            queue.Charged <- queue.Charged - queue.Charges.[serial % maxOutstanding]
        else
            if handle > 0 then bufRelease handle
            retire queue
    not queue.Lane.Closed

/// Queue a frozen envelope, which stays owned by the caller, without waiting for
/// its result. Returns its serial, or 0 as submit does, or if admits is false. A
/// lane that serves but does not take an admitted envelope is retired.
let defer (queue: Deferred) (commands: FrozenBuf) : int =
    let length = bufFrozenLength commands
    let charge = deferredCharge length
    if not (validEnvelopeLength length) || not (admitsCharge queue charge) then 0
    else
        let serial = submit queue.Lane commands
        if serial <> 0 then
            queue.Charges.[serial % maxOutstanding] <- charge
            queue.Charged <- queue.Charged + charge
            queue.Queued <- queue.Queued + 1
        elif queue.Lane.Ready then retire queue
        serial

// ---- factory: more lanes on the installed worker ----------------------------
//
// A factory is the authority to ask the installed worker's owner for a lane. Only
// trusted code may hold one: never a guest, nor a client of a minted port. A
// request names the two server halves of a fresh pair, which already belong to the
// owner. It serves them only if the factory's holder has both client halves, so a
// request conveys no other right. Tickets are never reused: a late request or
// reply names dead rights, even after their rings are recycled.

/// The owner's one word on the announcement ring, once it serves.
let factoryServing = 1
/// The owner's one word on a new lane's empty reply ring, once it serves the lane.
let mintAccepted = 1
let factoryRingWords = 8
// The owner may be running a batch for another lane.
let private mintTimeout = 1000L<ms>

type Factory = private {
    Requests: SendEndpoint
    Announced: RecvEndpoint // closed after its one word
    mutable Serving: bool }

/// Wrap the client halves of an owner's request and announcement rings.
let createFactory requests announced : Factory =
    { Requests = requests; Announced = announced; Serving = false }

// Collect the announcement, without blocking.
let private serving (factory: Factory) : bool =
    if not factory.Serving && endpointTryRecv factory.Announced = factoryServing then
        factory.Serving <- true
        endpointCloseRecv factory.Announced |> ignore
    factory.Serving

/// Move the factory to a child. With onward, the child may move it again. After
/// None the caller's factory may be unusable: close it and do not start the child.
let moveFactory (child: ProcIdentity) (onward: bool) (factory: Factory) : Factory option =
    let served = serving factory
    let requests = endpointMoveSend factory.Requests child onward
    let announced =
        if served then 0L<recvendpoint> else endpointMoveRecv factory.Announced child onward
    // As in move: a ring that holds the announcement cannot move, so collect it.
    let known = served || (int64 announced = 0L && serving factory)
    if int64 requests <> 0L && (known || int64 announced <> 0L) then
        Some { Requests = requests; Announced = announced; Serving = known }
    else None

/// Give up the authority to mint. Lanes already minted stay open.
let closeFactory (factory: Factory) : unit =
    endpointCloseSend factory.Requests |> ignore
    endpointCloseRecv factory.Announced |> ignore

/// Open an independent lane on the installed worker. The caller owns the port and
/// may move it. Returns None at once if the worker does not serve yet or has ended,
/// which includes a failed installation, and soon if no lane is free. A busy worker
/// can block the caller for up to mintTimeout. The caller may try again.
let mint (factory: Factory) : Port option =
    let serial = if serving factory then endpointReceiverForSend factory.Requests else 0
    let owner = if serial > 0 then procIdentityForSerial serial else 0L<procidentity>
    if int64 owner = 0L then None
    else
        let struct (requestCtl, submit, requests) = endpointCreate requestRingWords
        let struct (resultCtl, replies, result) = endpointCreate completionRingWords
        let rx = int64 (endpointMoveRecv requests owner false)
        let tx = int64 (endpointMoveSend replies owner false)
        // Each right is sent as its ring, then its ticket.
        let sent =
            rx <> 0L && tx <> 0L &&
            endpointTrySend4To factory.Requests serial (int rx) (int (rx >>> 32)) (int tx) (int (tx >>> 32)) = 1
        if sent && syncUntil (EndpointRecv result) (deadlineInMs mintTimeout) = mintAccepted then
            Some (create submit result)
        else
            // The owner ignores the request if it is still queued, and ends the lane
            // if it has just accepted it.
            endpointRevoke requestCtl |> ignore
            endpointRevoke resultCtl |> ignore
            None
