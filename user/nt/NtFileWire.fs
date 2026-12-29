module NtFileWire

// File call ABI between an NT executive and the file service that owns its volume.
// A call has a 128-byte header with little endian fields, and a payload: Name
// (UTF-16LE) and then Data. Two transports carry it. Production uses the shared
// rings described above Window below. transact replaces a request with its reply in
// one 4 KiB frame, header first, and remains for callers which hold the client.
//
//   request                              reply
//    0 u32 magic       40 u32 Disposition    0 u32 magic        40 u64 Allocation
//    4 u32 op          44 u32 Options        4 u32 Status       48 u64 Creation
//    8 u64 Handle      48 u32 Attributes     8 u32 Information  56 u64 LastAccess
//   16 u64 Related     52 u32 Flag          12 u32 Attributes   64 u64 LastWrite
//   24 u32 NameBytes   56 u64 Creation      16 u64 Handle       72 u64 Change
//   28 u32 DataBytes   64 u64 LastAccess    24 u64 Id           80 u32 Links
//   32 u32 Access      72 u64 LastWrite     32 u64 Size         84 u32 Pending
//   36 u32 Share       80 u64 Change                            88 u32 NameBytes
//                      88 u64 Offset                            92 u32 DataBytes
//                      96 u32 Length
//
// Used only in the rings:
//  100 u32 Volume                         112 u64 Cookie, copied from the request
//  104 u32 Bulk, the payload's offset in the window
//  108 u32 BulkBytes, its capacity in both directions
//  112 u64 Cookie
//
// Op 18 queries volume space. It takes no Handle, and its reply gives the total
// in Size and the free space in Allocation. Ops 19 to 39 and 40 to 49 are reserved,
// as are the Volumes 1 (D:), 2 (P:) and 3 (hives). The rings refuse them until
// something serves them, so a call meant for another volume cannot reach 0, W:.

[<Literal>]
let FrameBytes = 4096
[<Literal>]
let HeaderBytes = 128
/// Most that Name and Data can occupy together in a frame.
[<Literal>]
let PayloadBytes = 3968
[<Literal>]
let Magic = 0x3146544Eu

[<Literal>]
let private OpFirst = 1u
[<Literal>]
let private OpRead = 3u
[<Literal>]
let private OpWrite = 4u
[<Literal>]
let private OpQueryEa = 15u
[<Literal>]
let private OpLast = 18u

[<Literal>]
let private StatusInvalidParameter = 0xC000000Du
[<Literal>]
let private StatusBufferOverflow = 0x80000005u

let private get32 (b: byte[]) (at: int) : uint32 =
    uint32 b.[at] ||| (uint32 b.[at + 1] <<< 8) ||| (uint32 b.[at + 2] <<< 16) ||| (uint32 b.[at + 3] <<< 24)

let private get64 (b: byte[]) (at: int) : uint64 =
    uint64 (get32 b at) ||| (uint64 (get32 b (at + 4)) <<< 32)

let private put32 (b: byte[]) (at: int) (v: uint32) : unit =
    b.[at] <- byte (v &&& 0xFFu)
    b.[at + 1] <- byte ((v >>> 8) &&& 0xFFu)
    b.[at + 2] <- byte ((v >>> 16) &&& 0xFFu)
    b.[at + 3] <- byte ((v >>> 24) &&& 0xFFu)

let private put64 (b: byte[]) (at: int) (v: uint64) : unit =
    put32 b at (uint32 (v &&& 0xFFFFFFFFUL))
    put32 b (at + 4) (uint32 (v >>> 32))

let private clear (b: byte[]) : unit =
    for i = 0 to b.Length - 1 do b.[i] <- 0uy

let private slice (b: byte[]) (at: int) (count: int) : byte[] =
    let part = Array.zeroCreate<byte> count
    for i = 0 to count - 1 do part.[i] <- b.[at + i]
    part

let private place (b: byte[]) (at: int) (part: byte[]) : unit =
    for i = 0 to part.Length - 1 do b.[at + i] <- part.[i]

/// Allocates nothing until every length has been checked. The header must be private
/// to the caller. fetch copies a range of the payload, which has limit bytes. Without
/// withData, Data stays empty.
let private decode (header: byte[]) (limit: uint32) (withData: bool) (fetch: int -> int -> byte[])
                   : NtFileService.Request option =
    let op = get32 header 4
    let nameBytes = get32 header 24
    let dataBytes = get32 header 28
    let flag = get32 header 52
    let length = get32 header 96
    if get32 header 0 <> Magic || op < OpFirst || op > OpLast then None
    // Subtract instead of adding, so that the sum cannot wrap.
    elif nameBytes > limit || dataBytes > limit - nameBytes || (nameBytes &&& 1u) <> 0u then None
    elif flag > 1u || length > 0x7FFFFFFFu then None
    else
        let name = int nameBytes
        let bounded = if (op = OpRead || op = OpQueryEa) && length > limit then limit else length
        let request : NtFileService.Request =
            { Op = int op
              Handle = get64 header 8
              Related = get64 header 16
              Name = fetch 0 name
              Access = get32 header 32
              Share = get32 header 36
              Disposition = get32 header 40
              Options = get32 header 44
              Attributes = get32 header 48
              Creation = get64 header 56
              LastAccess = get64 header 64
              LastWrite = get64 header 72
              Change = get64 header 80
              Offset = get64 header 88
              Length = int bounded
              Data = (if withData then fetch name (int dataBytes) else [||])
              Flag = (flag = 1u) }
        Some request

/// Only the header, into a cleared one. True if the payload fits in limit bytes: the
/// caller must then place it.
let private encode (header: byte[]) (limit: int) (reply: NtFileService.Reply) : bool =
    let name = reply.Name.Length
    let data = reply.Data.Length
    let fits = name <= limit && data <= limit - name
    put32 header 0 Magic
    // The operation has already happened, so an overflow still reports the fixed
    // fields: losing a new Handle would leak it. No payload bytes are delivered.
    put32 header 4 (if fits then reply.Status else StatusBufferOverflow)
    put32 header 8 (if fits then reply.Information else 0u)
    put32 header 12 reply.Attributes
    put64 header 16 reply.Handle
    put64 header 24 reply.Id
    put64 header 32 reply.Size
    put64 header 40 reply.Allocation
    put64 header 48 reply.Creation
    put64 header 56 reply.LastAccess
    put64 header 64 reply.LastWrite
    put64 header 72 reply.Change
    put32 header 80 reply.Links
    put32 header 84 (if reply.Pending then 1u else 0u)
    if fits then
        put32 header 88 (uint32 name)
        put32 header 92 (uint32 data)
    fits

/// Run the request in frame and replace it with the reply. False, leaving frame
/// untouched, only if it is not exactly one page. A malformed request is answered
/// with STATUS_INVALID_PARAMETER and never reaches the volume.
let transact (client: NtFileService.Client) (frame: byte[]) : bool =
    if frame.Length <> FrameBytes then false
    else
        let request = decode frame (uint32 PayloadBytes) true (fun at count -> slice frame (HeaderBytes + at) count)
        // Nothing of the request may survive into the reply.
        clear frame
        match request with
        | None ->
            put32 frame 0 Magic
            put32 frame 4 StatusInvalidParameter
        | Some r ->
            let reply = NtFileService.dispatch client r
            if encode frame PayloadBytes reply then
                place frame HeaderBytes reply.Name
                place frame (HeaderBytes + reply.Name.Length) reply.Data
        true

// ---- rings ------------------------------------------------------------------
// One window of memory per grant, shared by the guest and the service.
//
//      0 u32 magic, u32 version, u32 entries, u32 bulk start, u32 window bytes
//     64 u32 SubmitTail    (guest)     192 u32 CompleteTail  (service)
//    128 u32 SubmitHead    (service)   256 u32 CompleteHead  (guest)
//   4096 submission ring: 32 request headers
//   8192 completion ring: 32 reply headers
//  12288 bulk area, to the end of the window
//
// Each ring has one producer and one consumer. Indices count up and wrap at 2^32,
// and an entry's slot is its index modulo 32. The guest gives each call a range of
// the bulk area, for the payload of its request and then of its reply. Until it has
// consumed the completion, which it knows by the Cookie, the call is in flight: it
// must not reuse the range, nor have more than 32 such calls.
//
// The guest can write any of this at any time. So the service never relies on what
// it wrote there, and checks a private copy of every header it reads. A bad call is
// answered with STATUS_INVALID_PARAMETER. Impossible indices end the service.

[<Literal>]
let WindowMagic = 0x3252544Eu
[<Literal>]
let WindowVersion = 1u
[<Literal>]
let RingEntries = 32
[<Literal>]
let BulkStart = 12288
/// A window is a power of two between these. Even the least can move 64 KiB in one
/// call. The most can move 1 MiB, with nearly as much left for other calls.
[<Literal>]
let MinWindowBytes = 131072
[<Literal>]
let MaxWindowBytes = 2097152

[<Literal>]
let private SubmitTailAt = 64
[<Literal>]
let private SubmitHeadAt = 128
[<Literal>]
let private CompleteTailAt = 192
[<Literal>]
let private CompleteHeadAt = 256
[<Literal>]
let private SubmitRingAt = 4096
[<Literal>]
let private CompleteRingAt = 8192
/// Most file data in one volume transaction, and so in one managed array: a guest
/// must not be able to exhaust the owner's heap with a large transfer.
[<Literal>]
let private SliceBytes = 65536

/// Access to one window, by byte offset. Callers check all bounds first.
[<NoEquality; NoComparison>]
type Window =
    { Bytes: int
      Load: int -> uint32
      /// Every earlier store becomes visible before this one.
      Publish: int -> uint32 -> unit
      /// A private copy of a range: offset, then count.
      Fetch: int -> int -> byte[]
      Store: int -> byte[] -> unit }

/// The service's own indices. Their copies in the window only inform the guest.
type Cursor = { mutable Submitted: uint32; mutable Completed: uint32 }

let newCursor () : Cursor = { Submitted = 0u; Completed = 0u }

let private distance (later: uint32) (earlier: uint32) : int64 =
    (int64 later - int64 earlier) &&& 0xFFFFFFFFL

let private following (index: uint32) : uint32 =
    uint32 ((int64 index + 1L) &&& 0xFFFFFFFFL)

let private entryAt (ring: int) (index: uint32) : int =
    ring + int (index &&& uint32 (RingEntries - 1)) * HeaderBytes

/// Move up to total bytes between the file and the window at start, with one
/// transaction for each slice. If a later slice fails, the reply gives the bytes
/// that did move, and the guest's next call meets the error itself. The reply's Data
/// is empty: what was read is already in the window.
let private transfer (w: Window) (client: NtFileService.Client) (live: unit -> bool)
                     (r: NtFileService.Request) (start: int) (total: int) : NtFileService.Reply =
    let write = r.Op = int OpWrite
    // Each slice of an append goes to the end that the last one left.
    let atEnd = write && (r.Flag || r.Offset = 0xFFFFFFFFFFFFFFFFUL)
    let run (moved: int) : NtFileService.Reply =
        let offset = if atEnd then r.Offset else r.Offset + uint64 moved
        // Later slices start on a block, so that no block is written twice.
        let skew = if atEnd then 0 else int (offset &&& 4095UL)
        let count = min (total - moved) (SliceBytes - skew)
        let part : NtFileService.Request =
            { r with
                Offset = offset
                Length = count
                Data = (if write then w.Fetch (start + moved) count else [||]) }
        NtFileService.dispatch client part
    let mutable reply = run 0
    let mutable moved = 0
    let mutable more = reply.Status = 0u
    while more do
        // reply is the success of the slice at moved.
        let count = if write then int reply.Information else reply.Data.Length
        if not write then w.Store (start + moved) reply.Data
        moved <- moved + count
        more <- false
        if count > 0 && moved < total && (write || r.Offset + uint64 moved < reply.Size) && live () then
            let next = run moved
            if next.Status = 0u then
                reply <- next
                more <- true
    if reply.Status <> 0u then reply
    else { reply with Information = uint32 moved; Name = [||]; Data = [||] }

/// Serve one request header, already copied out of the ring, into a cleared reply
/// header. Returns how much of the bulk budget the call used.
let private complete (w: Window) (client: NtFileService.Client) (live: unit -> bool)
                     (request: byte[]) (reply: byte[]) (budget: uint32) : uint32 =
    let op = get32 request 4
    let bulk = get32 request 104
    let size = get32 request 108
    let limit = uint32 w.Bytes
    let placed = size <= budget && bulk >= uint32 BulkStart && bulk <= limit && size <= limit - bulk
    let decoded =
        if not placed || get32 request 100 <> 0u then None
        // A write's data is copied slice by slice instead.
        else decode request size (op <> OpWrite) (fun at count -> w.Fetch (int bulk + at) count)
    match decoded with
    | None ->
        put32 reply 0 Magic
        put32 reply 4 StatusInvalidParameter
    | Some r when op = OpRead ->
        let result = transfer w client live r (int bulk) r.Length
        encode reply 0 result |> ignore
        if result.Status = 0u then put32 reply 92 result.Information
    | Some r when op = OpWrite ->
        let result = transfer w client live r (int bulk + r.Name.Length) (int (get32 request 28))
        encode reply 0 result |> ignore
    | Some r ->
        let result = NtFileService.dispatch client r
        if encode reply (int size) result then
            w.Store (int bulk) result.Name
            w.Store (int bulk + result.Name.Length) result.Data
    put64 reply 112 (get64 request 112)
    if placed then size else 0u

/// Serve, in order, every call submitted before this began. False if the indices are
/// impossible, or once live is false: the window must then not be served again.
let serve (w: Window) (cursor: Cursor) (client: NtFileService.Client) (live: unit -> bool) : bool =
    let count = distance (w.Load SubmitTailAt) cursor.Submitted
    // Completions which the guest has not consumed are still in flight too.
    let unread = distance cursor.Completed (w.Load CompleteHeadAt)
    if count > int64 RingEntries || unread > int64 RingEntries - count then false
    else
        // The ranges of calls in flight are disjoint, so together they fit in the bulk
        // area. This limits the work of a guest which breaks that rule.
        let mutable budget = uint32 (w.Bytes - BulkStart)
        let mutable left = int count
        let mutable ok = live ()
        while ok && left > 0 do
            let request = w.Fetch (entryAt SubmitRingAt cursor.Submitted) HeaderBytes
            cursor.Submitted <- following cursor.Submitted
            w.Publish SubmitHeadAt cursor.Submitted
            let reply = Array.zeroCreate<byte> HeaderBytes
            budget <- budget - complete w client live request reply budget
            w.Store (entryAt CompleteRingAt cursor.Completed) reply
            cursor.Completed <- following cursor.Completed
            w.Publish CompleteTailAt cursor.Completed
            left <- left - 1
            ok <- live ()
        ok

#if !HOST_TEST
// ---- transport --------------------------------------------------------------
// Served by the volume owner's event loop, as in HvBlock's delegated disks. The
// volume never leaves the binding process; the worker holds only an endpoint pair.
// The worker allocates the window, one contiguous buffer, maps it into its guest and
// shares it once with the service. No file data passes through the worker. The
// worker, its guest's host and the service each hold a reference to the window.
//
// The endpoints carry only control, one request at a time:
//   [1, 0, 0, 0]        serve the submission ring
//   [2, bytes, 0, buf]  once, before any other: buf grants the window
// The answer is one word, 0. A refusal ends the service instead.

[<Literal>]
let private RingHeader = 1
[<Literal>]
let private WindowHeader = 2

[<Literal>]
let private FileRights = 0x001F01FFu

type Service = private {
    SvcVolume: NtFileService.Volume
    SvcOwnerLive: unit -> bool
    SvcCleanup: unit -> unit // closes the volume; run once, by retire
    SvcRequests: RecvEndpoint
    SvcReplies: SendEndpoint
    SvcRequestCtl: EndpointCtl
    SvcReplyCtl: EndpointCtl
    SvcCursor: Cursor
    mutable SvcBuffer: int // this process's reference to the window, 0 until granted
    mutable SvcWindow: Window option
    mutable SvcHolder: int // serial of the only worker served, 0 until moved
    mutable SvcClient: NtFileService.Client option
    mutable SvcLive: bool // accepting requests; false from unbind on
    mutable SvcClientLive: bool // the client's grant; true until it is revoked
    mutable SvcBusy: bool // the volume is running, perhaps in a nested event loop
    mutable SvcOmitted: bool // a wait was built without the event while busy
    mutable SvcRetired: bool
}

/// Kept by the binding process, and good for one move.
type Grant = private {
    GrantService: Service
    GrantRequests: SendEndpoint
    GrantReplies: RecvEndpoint
    mutable GrantUsed: bool
}

/// Usable only by the worker it was moved to.
type Port = private {
    PortRequests: SendEndpoint
    PortReplies: RecvEndpoint
}

// SvcLive last: the owner's callback may itself unbind.
let private current (service: Service) : bool = service.SvcOwnerLive () && service.SvcLive

let private revokePair (first: EndpointCtl) (second: EndpointCtl) : unit =
    if first <> 0L<endpointctl> then endpointRevoke first |> ignore
    if second <> 0L<endpointctl> then endpointRevoke second |> ignore

// The client and the window may be in use further up this stack, so whoever clears
// SvcBusy must come back here. The endpoints are already fenced. The client's grant
// must still be live while it is revoked, or its delete-on-close files would survive,
// and the volume can close only after that. SvcRetired is set first: revoking does
// I/O, and a nested event loop may unbind again.
let private retire (service: Service) : unit =
    if not service.SvcLive && not service.SvcBusy && not service.SvcRetired then
        service.SvcRetired <- true
        service.SvcWindow <- None
        if service.SvcBuffer <> 0 then
            bufRelease service.SvcBuffer
            service.SvcBuffer <- 0
        match service.SvcClient with
        | Some client ->
            service.SvcClient <- None
            NtFileService.revoke client
        | None -> ()
        service.SvcClientLive <- false
        service.SvcCleanup ()
        putS "[NT-FILES] revoked\n"

/// Serve a volume to one worker for as long as live holds. Each bind has fresh
/// endpoints, with nothing queued on them, so the grant can be moved. On Some the
/// service owns cleanup, and runs it exactly once, when it retires. On None the
/// caller still owns it, and it has not run.
let bind (volume: NtFileService.Volume) (live: unit -> bool) (cleanup: unit -> unit) : (Service * Grant) option =
    if not (live ()) then None
    else
        // One four-word request and one reply word fit at a time.
        let struct (requestCtl, requestTx, requestRx) = endpointCreate 8
        let struct (replyCtl, replyTx, replyRx) = endpointCreate 2
        if requestCtl = 0L<endpointctl> || replyCtl = 0L<endpointctl> then
            revokePair requestCtl replyCtl
            None
        else
            let service : Service =
                { SvcVolume = volume; SvcOwnerLive = live; SvcCleanup = cleanup
                  SvcRequests = requestRx; SvcReplies = replyTx
                  SvcRequestCtl = requestCtl; SvcReplyCtl = replyCtl
                  SvcCursor = newCursor (); SvcBuffer = 0; SvcWindow = None
                  SvcHolder = 0; SvcClient = None
                  SvcLive = true; SvcClientLive = true
                  SvcBusy = false; SvcOmitted = false; SvcRetired = false }
            let grant : Grant =
                { GrantService = service; GrantRequests = requestTx; GrantReplies = replyRx; GrantUsed = false }
            Some (service, grant)

/// Revoke both endpoints, then the client, then close the volume. A waiting worker
/// sees EOF. Call this while the owner is still live. Harmless when repeated, and
/// safe from inside a file call: all but the endpoints then waits for that call.
let unbind (service: Service) : unit =
    if service.SvcLive then
        service.SvcLive <- false
        // This process outlives the service, so a queued request must not leave its
        // window grant pending here. The endpoint holds at most one request.
        let sender = endpointSenderForRecv service.SvcRequests
        let struct (header, _, _, buf) = endpointTryRecv4 service.SvcRequests
        if header >= 0 && buf <> 0 && bufTakeFrom buf sender = 1 then bufRelease buf
        revokePair service.SvcRequestCtl service.SvcReplyCtl
    retire service

// Open the volume to the worker that now holds both client ends.
let private admit (service: Service) (holder: int) : bool =
    // Endpoint tickets are never reused, so neither is this generation.
    let generation = uint64 (int64 service.SvcRequestCtl)
    // Not SvcLive: a call in progress and the final revoke both outlast unbind.
    let live () = service.SvcOwnerLive () && service.SvcClientLive
    service.SvcBusy <- true
    let admitted =
        match NtFileService.grant service.SvcVolume (uint64 holder) generation live [||] FileRights with
        | Ok client ->
            service.SvcHolder <- holder
            service.SvcClient <- Some client
            true
        | Error _ -> false
    service.SvcBusy <- false
    admitted && service.SvcLive

/// Bind the grant to a worker, while wiring its spawn. Works once. Half the pair
/// may have moved when this fails, so a failure also ends the service.
let move (grant: Grant) (child: ProcIdentity) : Port option =
    let service = grant.GrantService
    if grant.GrantUsed || not (current service) then None
    else
        grant.GrantUsed <- true
        let tx = endpointMoveSend grant.GrantRequests child false
        let rx = endpointMoveRecv grant.GrantReplies child false
        // Name the holder from the endpoints themselves, not from the argument.
        let holder = endpointSenderForRecv service.SvcRequests
        let bound =
            tx <> 0L<sendendpoint> && rx <> 0L<recvendpoint> && holder > 0 &&
            holder = int (int64 child >>> 32) &&
            endpointReceiverForSend service.SvcReplies = holder
        if bound && admit service holder then Some { PortRequests = tx; PortReplies = rx }
        else
            unbind service
            None

let private windowOver (start: KPtr) (bytes: int) : Window =
    { Bytes = bytes
      Load = fun at -> uint32 (kRd32 start (at * 1<bytes>))
      Publish = fun at value ->
          cpuMfence ()
          kWr32 start (at * 1<bytes>) (int value)
      Fetch = fun at count -> Rt.bytesCopyOut (kAdd start (at * 1<bytes>)) (count * 1<bytes>)
      Store = fun at data -> kCopyArrayBytes (kAdd start (at * 1<bytes>)) data 0 data.Length }

// The caller holds buf. On true, that reference is the service's until it retires.
let private adopt (service: Service) (buf: int) (bytes: int) : bool =
    let sized = bytes >= MinWindowBytes && bytes <= MaxWindowBytes && (bytes &&& (bytes - 1)) = 0
    if service.SvcBuffer <> 0 || not sized || bufLen buf <> bytes || bufIsContig buf <> 1 then false
    else
        let start = bufAddrPtr buf
        if kIsNull start then false
        else
            service.SvcBuffer <- buf
            service.SvcWindow <- Some (windowOver start bytes)
            true

let private pump (service: Service) : unit =
    // An event kept from before an unbind can still fire. It has nothing to do.
    if service.SvcLive && not service.SvcBusy then
        service.SvcBusy <- true
        // Queued words prevent a move, so this is the author of the request.
        let sender = endpointSenderForRecv service.SvcRequests
        let struct (header, first, second, buf) = endpointTryRecv4 service.SvcRequests
        // Consume the grant even if the request is then refused.
        let granted = header >= 0 && buf <> 0 && bufTakeFrom buf sender = 1
        // Negative is EOF, revocation or a torn request, never a whole one.
        let authentic =
            header >= 0 && sender > 0 && sender = service.SvcHolder &&
            endpointReceiverForSend service.SvcReplies = sender && procSerialAlive sender = 1 &&
            current service
        let adopted =
            authentic && granted && header = WindowHeader && second = 0 && adopt service buf first
        if granted && not adopted then bufRelease buf
        let rung = authentic && header = RingHeader && first = 0 && second = 0 && buf = 0
        let ok =
            match service.SvcClient, service.SvcWindow with
            | Some client, Some window when rung ->
                serve window service.SvcCursor client (fun () -> current service)
            | _ -> adopted
        let served = ok && current service && endpointTrySendTo service.SvcReplies sender 0 = 1
        service.SvcBusy <- false
        // Also completes an unbind made during the call.
        if not served then unbind service

/// Keep this in the owner's wait. Each firing serves at most one doorbell, whose
/// calls together move at most one window of data, and yields 0 while the event stays
/// valid. It yields 1 once the service has ended, or if a nested wait fires it
/// mid-request: ask again, and get Never.
let serviceEvent (service: Service) : Event =
    if not service.SvcLive then Never
    elif service.SvcBusy then
        // Left out of this wait, so the request in progress must report it.
        service.SvcOmitted <- true
        Never
    else
        Wrap(EndpointReadable service.SvcRequests, fun _ ->
            let stale = not service.SvcLive || service.SvcBusy
            pump service
            if stale || not service.SvcLive then 1
            elif service.SvcOmitted then
                service.SvcOmitted <- false
                1
            else 0)

/// The worker's end of an accepted window.
type Rings = private { RingPort: Port; RingBuffer: int; RingStart: KPtr; RingBytes: int }

// Send one request and wait for its answer. An unbind ends the wait. Never call this
// in the serving process, which would wait for its own answer.
let private ask (port: Port) (header: int) (first: int) (buf: int) : bool =
    let receiver = endpointReceiverForSend port.PortRequests
    receiver > 0 &&
    endpointTrySend4To port.PortRequests receiver header first 0 buf = 1 &&
    syncUntil (endpointRecvEvent port.PortReplies) deadlineNever = 0

// The smaller windows are for when memory is short or fragmented.
let private allocateWindow () : struct (int * int) =
    let mutable bytes = MaxWindowBytes
    let mutable buf = bufAllocTry bytes
    while buf = 0 && bytes > MinWindowBytes do
        bytes <- bytes / 2
        buf <- bufAllocTry bytes
    struct (buf, bytes)

/// Create the window and grant it to the service, in the worker. Works once for each
/// port. If the service refuses, it has ended.
let openRings (port: Port) : Rings option =
    let struct (buf, bytes) = allocateWindow ()
    if buf = 0 then None
    else
        let start = if bufIsContig buf = 1 then bufAddrPtr buf else kptrNull
        let receiver = endpointReceiverForSend port.PortRequests
        let shared =
            if kIsNull start || receiver <= 0 then false
            else
                // The buffer is recycled, and the guest will see every byte of it.
                kZero start (bytes * 1<bytes>)
                kWr32 start 0<bytes> (int WindowMagic)
                kWr32 start 4<bytes> (int WindowVersion)
                kWr32 start 8<bytes> RingEntries
                kWr32 start 12<bytes> BulkStart
                kWr32 start 16<bytes> bytes
                bufShareTo buf receiver = 1
        if shared && ask port WindowHeader bytes buf then
            Some { RingPort = port; RingBuffer = buf; RingStart = start; RingBytes = bytes }
        else
            // Revocation can discard a queued request before the service takes the
            // grant. This only undoes a grant still pending.
            if shared then bufCancelGrant buf receiver
            bufRelease buf
            None

/// The window as contiguous whole pages, to map into the guest. Page tables must
/// borrow them, never free them, and be gone before closeRings.
let ringMemory (rings: Rings) : struct (KPtr * int<bytes>) =
    struct (rings.RingStart, rings.RingBytes * 1<bytes>)

/// Keep the window allocated until holder retires, even if this process fails before
/// joining it. The grant is never taken: holder's retirement drops it.
let pinRings (rings: Rings) (holder: ProcIdentity) : bool =
    bufShareTo rings.RingBuffer (int (int64 holder >>> 32)) = 1

/// Have the service complete every submitted call. 0, or 1 once the service has ended
/// for good.
let doorbell (rings: Rings) : int =
    if ask rings.RingPort RingHeader 0 0 then 0 else 1

/// Wipe and release the window, once, after the guest's page tables are gone.
let closeRings (rings: Rings) : unit =
    kZero rings.RingStart (rings.RingBytes * 1<bytes>)
    bufRelease rings.RingBuffer
#endif
