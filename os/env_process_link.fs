module EnvProcessLink

open Units
open Addr
open Base
open Page
open Hw
open Rt
open UmSection

// Endpoints of one ring-3 environment. Every granted WireIpc pair gets its own
// RingLink, driven here from the kernel side, so a guest names an endpoint only
// by the ring it writes to. Handles, serials and kernel tickets stay here.
//
// Guest view (each link is laid out as in ring_link.fs):
//   0x8000FC0000                  bootstrap: the grants, then Ready
//   0x8001000000 + (n-1)*0x40000  endpoint n, 1..15: first those of `required`, in
//                                 order, then the ones granted while running
//   0x8003000000                  one RO page of contract fingerprints: at role ID
//                                 * 16, le64 Request then le64 Response. Zero
//                                 except for roles 2, 16, 18 and 20 in `required`
//   0x8004000000 + (n-1)*0x20000  snapshots, endpoints of roles 16 and 18 only:
//                                 15 pages RW from the guest, a guard page,
//                                 then 15 pages RO to the guest
//   0x8010000000                  snapshots from the guest on the endpoint of role
//                                 20 (Window v1, rights 1): 563 pages RW, enough
//                                 for 960x600 pixels. Nothing in the other direction
//
// Ring messages. A frame is le64 abi, le32 id, then up to 13 le32 words:
//   tag 0  the frame alone
//   tag 1  the frame, le32 byte count; the contents are in the sender's snapshot
//          area, which the sender leaves alone until the message is consumed
//   tag 2  the frame, le32 endpoint token (n ||| generation <<< 16), le32 ticket: a
//          grant, to the guest only. The ticket is positive and conveys nothing: it
//          repeats the token, never a host ticket. Endpoint n is mapped before the
//          message is queued, and has the role named by the bootstrap frame, or else
//          that of the endpoint the message arrived on
// The slot header's own ticket is always 0. An endpoint number is never reused.

let private bootstrapVa = 0x8000FC0000L
let private endpointVa = 0x8001000000L
let private endpointStride = 0x40000L
let private abiVa = 0x8003000000L
let private snapshotVa = 0x8004000000L
let private snapshotStride = 0x20000L
let private snapshotPages = 15
let private snapshotInOffset = 0x10000L
let private maxSnapshot = 61440
let private pixelVa = 0x8010000000L
let private pixelPages = 563
let private maxPixels = 960 * 600 * 4

let private maxEndpoints = 15
let private tokenGeneration = 1

let private cpuRole = 2
let private packageRole = 16
let private blockRole = 18
let private windowRole = 20
let private isBulk (role: Environment.Role) = role.Id = packageRole || role.Id = blockRole
let private isWindow (role: Environment.Role) = role.Id = windowRole && role.Version = 1 && role.Rights = 1

// Longest snapshot in each direction, 0 for none.
let private outgoingLimit role = if isBulk role then maxSnapshot elif isWindow role then maxPixels else 0
let private incomingLimit role = if isBulk role then maxSnapshot else 0

let private plainTag = 0u
let private snapshotTag = 1u
let private grantTag = 2u

let private frameHeader = 12
let private maxFrame = 64

// RingLink results
let private errAgain = -11
let private errProtocol = -71

type internal Lane = {
    Slot: int
    Role: Environment.Role
    Channel: Wire.Channel<unit>           // Tx and Rx, as the route sees them
    Tx: SendEndpoint
    Rx: RecvEndpoint
    Peer: int                             // serial both halves are pinned to, 0 = none
    Host: RingLink.End
    Guest: RingLink.End
    Snapshot: UserProcess.SharedRegion option // outgoing pages, then any incoming
    mutable Direct: bool                  // only the route serves it; Tx and Rx are just its name
    mutable Outgoing: Wire.Frame option   // taken from the guest, not yet sent
    mutable Incoming: Wire.Frame option   // from the peer or the route, not yet queued
    mutable Token: int                    // endpoint granted by Incoming, or 0
    mutable Sent: int                     // our ring head
    mutable SnapshotEnd: int              // guest tail that frees the incoming area
    mutable TxDone: bool
    mutable RxDone: bool
    mutable Open: bool
}

type Links = private {
    Proc: UserProcess.UserProc
    BootHost: RingLink.End
    BootGuest: RingLink.End
    Init: GuestInit.State
    Route: (Wire.Channel<unit> -> Wire.Frame -> Wire.Frame option) option
    Lanes: Lane option[]                  // endpoint n is Lanes.[n-1]
    mutable Used: int                     // endpoints opened so far
    mutable Live: bool
}

[<RequireQualifiedAccess>]
type private Feed =
    | Empty
    | Blocked
    | Closed
    | Failed

// ---- records ----------------------------------------------------------------

let private put32 (data: byte[]) at (value: int) =
    for i = 0 to 3 do
        data.[at + i] <- byte ((value >>> (8 * i)) &&& 0xFF)

let private get32 (data: byte[]) at =
    int data.[at] ||| (int data.[at + 1] <<< 8) ||| (int data.[at + 2] <<< 16) ||| (int data.[at + 3] <<< 24)

let private frameBytes (frame: Wire.Frame) = frameHeader + Wire.count frame * 4

// The caller fills the trailer, which starts at frameBytes.
let private encode (frame: Wire.Frame) trailer : byte[] =
    let data = Array.zeroCreate<byte> (frameBytes frame + trailer)
    let abi = Wire.abi frame
    put32 data 0 (int abi)
    put32 data 4 (int (abi >>> 32))
    put32 data 8 (Wire.id frame)
    for i = 0 to Wire.count frame - 1 do
        put32 data (frameHeader + i * 4) (Wire.word frame i)
    data

let private tokenOf slot = slot ||| (tokenGeneration <<< 16)

// A frame whose attached channel became an endpoint of the guest. The guest wants
// a positive ticket after the token, and must not learn a real one.
let private encodeGrant (frame: Wire.Frame) token : byte[] =
    let data = encode frame 8
    let trailer = frameBytes frame
    put32 data trailer token
    put32 data (trailer + 4) token
    data

// length excludes any trailer. The contract itself is checked by the peer's codec.
let private decode (data: byte[]) length : Wire.Frame option =
    if length < frameHeader || length > maxFrame || (length &&& 3) <> 0 then None
    else
        let id = get32 data 8
        if id = 0 || id = -2147483648 then None
        else
            let abi = (int64 (get32 data 0) &&& 0xFFFFFFFFL) ||| (int64 (get32 data 4) <<< 32)
            let words = (length - frameHeader) / 4
            let frame = Wire.create abi id words
            for i = 0 to words - 1 do
                Wire.put frame i (get32 data (frameHeader + i * 4))
            Some frame

// ---- snapshots --------------------------------------------------------------

// The run may be recycled, and the receiver can reach its padding.
let private clearPadding h size =
    let mutable start = 0
    for i = 0 to bufChunks h - 1 do
        let bytes = bufChunkBytes h i
        let used = min bytes (max 0 (size - start))
        if used < bytes then kZero (kAdd (bufChunkPtr h i) (used * 1<bytes>)) ((bytes - used) * 1<bytes>)
        start <- start + bytes

// Only while the guest is stopped. Returns a buffer this process holds, or 0.
let private copyFromGuest (region: UserProcess.SharedRegion) size : int =
    // A surface in a power-of-two run would have almost as much padding as pixels.
    let exact = if size > maxSnapshot then bufAllocFrameTry size else 0
    let h = if exact <> 0 then exact else bufAlloc size
    if h = 0 then 0
    else
        clearPadding h size
        let mutable offset = 0
        let mutable ok = true
        while ok && offset < size do
            let count = min 4096 (size - offset)
            let target = bufAtPtr h offset count
            if target = kptrNull then ok <- false
            else
                kCopy target region.Frames.[offset / 4096] (count * 1<bytes>)
                offset <- offset + count
        if ok then h
        else
            bufRelease h
            0

let private copyToGuest (region: UserProcess.SharedRegion) h size : bool =
    let mutable offset = 0
    let mutable ok = true
    while ok && offset < size do
        let count = min 4096 (size - offset)
        let source = bufAtPtr h offset count
        if source = kptrNull then ok <- false
        else
            kCopy region.Frames.[snapshotPages + offset / 4096] source (count * 1<bytes>)
            offset <- offset + count
    ok

let private outgoingVa role slot =
    if isWindow role then pixelVa else snapshotVa + int64 (slot - 1) * snapshotStride

// There is one place for pixels, so a second Window endpoint fails to map here.
let private openSnapshot (sb: UserProcess.UserProc) role slot : UserProcess.SharedRegion option =
    let outgoing = if isWindow role then pixelPages else snapshotPages
    let incoming = if incomingLimit role > 0 then snapshotPages else 0
    match UserProcess.createSharedRegion sb.Owner (outgoing + incoming) with
    | Error _ -> None
    | Ok region ->
        let va = outgoingVa role slot
        let mapped =
            match UserProcess.mapSharedRegion sb region va 0 outgoing UserProcess.PagePerm.ReadWrite with
            | Error _ -> false
            | Ok _ when incoming = 0 -> true
            | Ok _ ->
                match UserProcess.mapSharedRegion sb region (va + snapshotInOffset) snapshotPages snapshotPages UserProcess.PagePerm.ReadOnly with
                | Ok _ -> true
                | Error _ ->
                    UserProcess.unmapSharedRegion sb va |> ignore
                    false
        if mapped then Some region
        else
            UserProcess.releaseSharedRegion region
            None

let private closeSnapshot (sb: UserProcess.UserProc) role slot (region: UserProcess.SharedRegion) =
    let va = outgoingVa role slot
    UserProcess.unmapSharedRegion sb va |> ignore
    if incomingLimit role > 0 then UserProcess.unmapSharedRegion sb (va + snapshotInOffset) |> ignore
    UserProcess.releaseSharedRegion region

// ---- contract fingerprints --------------------------------------------------

let private putAbi (page: KPtr) id (request: int64) (response: int64) =
    kWr64 page (id * 16 * 1<bytes>) request
    kWr64 page ((id * 16 + 8) * 1<bytes>) response

// The mapping keeps the page alive after the handle is released.
let private openAbiTable (sb: UserProcess.UserProc) (required: Environment.Role[]) : bool =
    match UserProcess.createSharedRegion sb.Owner 1 with
    | Error _ -> false
    | Ok region ->
        let page = region.Frames.[0]
        kZero page 4096<bytes>
        for i = 0 to required.Length - 1 do
            let id = required.[i].Id
            if id = cpuRole then putAbi page id Cpu.RequestCodec.abi Cpu.ResponseCodec.abi
            elif id = packageRole then putAbi page id PackageRead.RequestCodec.abi PackageRead.ResponseCodec.abi
            elif id = blockRole then putAbi page id ScopedBlock.RequestCodec.abi ScopedBlock.ResponseCodec.abi
            elif isWindow required.[i] then putAbi page id Graphics.RequestCodec.abi EnvWindow.ResponseCodec.abi
        let mapped =
            match UserProcess.mapSharedRegion sb region abiVa 0 1 UserProcess.PagePerm.ReadOnly with
            | Ok _ -> true
            | Error _ -> false
        UserProcess.releaseSharedRegion region
        mapped

let private closeAbiTable (sb: UserProcess.UserProc) =
    UserProcess.unmapSharedRegion sb abiVa |> ignore

// ---- links ------------------------------------------------------------------

let private laneVa slot = endpointVa + int64 (slot - 1) * endpointStride

let private hasRoot (sb: UserProcess.UserProc) = sb.Alive && sb.Root <> kptrNull

// RingLink clears the guest's leaves through the root it was bound to. If the
// process was reaped first, against the contract of close, that root is already
// free: leaking the pair is then the only safe choice.
let private closeLink sb (host: RingLink.End) (guest: RingLink.End) =
    if hasRoot sb then RingLink.close guest
    RingLink.close host

let private openLink (sb: UserProcess.UserProc) (va: int64) : (RingLink.End * RingLink.End) option =
    match RingLink.create () with
    | None -> None
    | Some (host, guest) ->
        if RingLink.bind guest sb.Root (va * 1L<userva>) then Some (host, guest)
        else
            RingLink.close guest
            RingLink.close host
            None

let private closeEndpoints tx rx =
    endpointCloseSend tx |> ignore
    endpointCloseRecv rx |> ignore

let private dropOutgoing (lane: Lane) =
    match lane.Outgoing with
    | Some frame ->
        lane.Outgoing <- None
        WireIpc.discard frame
    | None -> ()

let private dropIncoming (lane: Lane) =
    lane.Token <- 0
    match lane.Incoming with
    | Some frame ->
        lane.Incoming <- None
        WireIpc.discard frame
    | None -> ()

// Give up both kernel endpoints. The guest sees the disconnected status, and can
// still read what is already in its ring; the pages stay mapped until close.
let private retireLane (lane: Lane) =
    if lane.Open then
        lane.Open <- false
        dropOutgoing lane
        dropIncoming lane
        closeEndpoints lane.Tx lane.Rx
        RingLink.call lane.Host 3L 0L 0L |> ignore

let private closeLane sb (lane: Lane) =
    retireLane lane
    closeLink sb lane.Host lane.Guest
    match lane.Snapshot with
    | Some region -> closeSnapshot sb lane.Role lane.Slot region
    | None -> ()

// Every endpoint of a role, with those granted over it while running.
let private retireRole (lanes: Lane option[]) id =
    for i = 0 to lanes.Length - 1 do
        match lanes.[i] with
        | Some lane when lane.Role.Id = id -> retireLane lane
        | _ -> ()

// The channel belongs to the lane only when this returns Some. Without a peer,
// only a route can serve it.
let private openLane sb slot (role: Environment.Role) (channel: Wire.Channel<unit>) routed : Lane option =
    let struct (tx, rx) = WireIpc.endpoints channel
    let receiver = endpointReceiverForSend tx
    let sender = endpointSenderForRecv rx
    let paired = receiver > 0 && sender = receiver
    let direct = routed && receiver <= 0 && sender <= 0
    if not (paired || direct) then None
    else
        match openLink sb (laneVa slot) with
        | None -> None
        | Some (host, guest) ->
            let shares = outgoingLimit role > 0
            let snapshot = if shares then openSnapshot sb role slot else None
            if shares && snapshot.IsNone then
                closeLink sb host guest
                None
            else
                Some {
                    Slot = slot
                    Role = role
                    Channel = channel
                    Tx = tx
                    Rx = rx
                    Peer = (if paired then receiver else 0)
                    Host = host
                    Guest = guest
                    Snapshot = snapshot
                    Direct = not paired
                    Outgoing = None
                    Incoming = None
                    Token = 0
                    Sent = 0
                    SnapshotEnd = 0
                    TxDone = false
                    RxDone = false
                    Open = true
                }

// Page tables alone do not show lazy regions, which have no leaves yet.
let private vacant (sb: UserProcess.UserProc) (va: int64) (bytes: int64) =
    let mutable ok = true
    for i = 0 to sb.Regions.Count - 1 do
        let r = sb.Regions.[i]
        if r.UserVa < va + bytes && va < r.UserVa + int64 r.Pages * 4096L then ok <- false
    ok

// ---- guest to peer ----------------------------------------------------------

let private decodeGuest (lane: Lane) tag (data: byte[]) : Wire.Frame option =
    if tag = plainTag then decode data data.Length
    elif tag = snapshotTag then
        match lane.Snapshot with
        | None -> None
        | Some region ->
            let length = data.Length - 4
            match decode data length with
            | None -> None
            | Some frame ->
                let size = get32 data length
                if size < 1 || size > outgoingLimit lane.Role then None
                else
                    let h = copyFromGuest region size
                    if h = 0 then None
                    else
                        Wire.attachBuffer frame (WireIpc.share h)
                        Some frame
    else None

// ---- peer to guest ----------------------------------------------------------

// RingLink has no query for the guest's receive cursor, so load it from the
// guest's control page. The caller has just had RingLink.ready validate it, and
// the guest is stopped. The value only decides when its own area is reused.
let private snapshotFree (root: KPtr) (lane: Lane) : int =
    let leaf = umLeafSlot root (laneVa lane.Slot * 1L<userva>)
    let entry = if leaf = kptrNull then 0L else kRd64 leaf 0<bytes>
    if (entry &&& 1L) = 0L then errProtocol
    else
        let control = kvaOfPaddr (paddrOf (entry &&& umPageAddressMask))
        // Cursors wrap, so compare the difference.
        if kRd32 control 64<bytes> - lane.SnapshotEnd >= 0 then 0 else errAgain

let private queue (lane: Lane) tag (data: byte[]) : int =
    let sent = RingLink.trySend lane.Host tag data
    if sent >= 0 then lane.Sent <- lane.Sent + 1
    sent

// The ring has room. Nonnegative when queued, errAgain to retry later.
let private deliver root (lane: Lane) (frame: Wire.Frame) : int =
    if lane.Token <> 0 then queue lane grantTag (encodeGrant frame lane.Token)
    elif Wire.kind frame = 0 then queue lane plainTag (encode frame 0)
    else
        match lane.Snapshot with
        | None -> errProtocol
        | Some region ->
            let free = snapshotFree root lane
            if free <> 0 then free
            else
                let h = WireIpc.handle (Wire.buffer frame)
                let size = bufLen h
                if size > incomingLimit lane.Role || not (copyToGuest region h size) then errProtocol
                else
                    let data = encode frame 4
                    put32 data (frameBytes frame) size
                    let sent = queue lane snapshotTag data
                    if sent >= 0 then lane.SnapshotEnd <- lane.Sent
                    sent

let private acceptable (lane: Lane) (frame: Wire.Frame) =
    match Wire.kind frame with
    | 0 -> true
    | 1 ->
        let limit = incomingLimit lane.Role
        limit > 0 && bufLen (WireIpc.handle (Wire.buffer frame)) <= limit
    | _ -> false

// WireIpc.receive consumes a record even when it cannot return it, so None after
// a length is a failure of the lane and never an empty poll. A direct lane is not
// polled at all: its provider may close the channel before returning a last reply.
let private takeFromPeer (lane: Lane) : Feed =
    let length = if lane.Direct then NOT_READY else trySync (endpointRecvEvent lane.Rx)
    if length = NOT_READY then Feed.Empty
    elif length < 0 then Feed.Closed
    elif endpointSenderForRecv lane.Rx <> lane.Peer then Feed.Failed
    else
        match WireIpc.receive lane.Rx length with
        | None -> Feed.Failed
        | Some frame ->
            lane.Incoming <- Some frame
            if acceptable lane frame then Feed.Blocked else Feed.Failed

// Empty means that nothing is held and the ring has room.
let private flushIncoming root (lane: Lane) : Feed =
    let mutable room = RingLink.ready lane.Host 2
    let mutable blocked = false
    if room > 0 then
        match lane.Incoming with
        | None -> ()
        | Some frame ->
            let sent = deliver root lane frame
            if sent >= 0 then
                dropIncoming lane
                room <- RingLink.ready lane.Host 2 // that may have been the last slot
            elif sent = errAgain then blocked <- true
            else room <- sent
    if room < 0 then Feed.Failed
    elif room = 0 || blocked then Feed.Blocked
    else Feed.Empty

let private feedGuest root (lane: Lane) : Feed =
    let mutable result = Feed.Empty
    let mutable more = true
    while more do
        match flushIncoming root lane with
        | Feed.Empty ->
            if lane.RxDone then
                result <- Feed.Closed
                more <- false
            else
                match takeFromPeer lane with
                | Feed.Blocked -> () // one frame is held; queue it next
                | other ->
                    result <- other
                    more <- false
        | other ->
            result <- other
            more <- false
    result

// ---- routed requests --------------------------------------------------------

// Which halves of a channel already belong to a lane.
let private owned (links: Links) (channel: Wire.Channel<unit>) : struct (bool * bool) =
    let struct (tx, rx) = WireIpc.endpoints channel
    let mutable send = false
    let mutable receive = false
    for i = 0 to links.Used - 1 do
        match links.Lanes.[i] with
        | Some lane ->
            if lane.Tx = tx then send <- true
            if lane.Rx = rx then receive <- true
        | None -> ()
    struct (send, receive)

// Closing its channel is how a provider learns that a grant was not taken. A half
// that a lane owns is left to that lane.
let private discardReply (links: Links) (reply: Wire.Frame) =
    if Wire.kind reply <> 2 then WireIpc.discard reply
    else
        let channel = Wire.channel<unit> reply
        let struct (tx, rx) = WireIpc.endpoints channel
        let struct (send, receive) = owned links channel
        Wire.detach reply |> ignore
        if not send then endpointCloseSend tx |> ignore
        if not receive then endpointCloseRecv rx |> ignore

// Turn the channel attached to a reply into the next endpoint, with the role of
// the lane it was requested on. Returns its token, or 0 with the channel still
// attached.
let private openGranted (links: Links) (lane: Lane) (reply: Wire.Frame) : int =
    let channel = Wire.channel<unit> reply
    let struct (send, receive) = owned links channel
    if send || receive || links.Used >= links.Lanes.Length then 0
    else
        let sb = links.Proc
        let slot = links.Used + 1
        // The guest may have mapped memory since create.
        let free =
            vacant sb (laneVa slot) endpointStride
            && vacant sb (snapshotVa + int64 (slot - 1) * snapshotStride) snapshotStride
        match (if free then openLane sb slot lane.Role channel true else None) with
        | None -> 0
        | Some granted ->
            Wire.detach reply |> ignore
            links.Lanes.[slot - 1] <- Some granted
            links.Used <- slot
            tokenOf slot

// Hold a routed reply for the guest. Incoming is free. False if the reply cannot
// be expressed on this lane.
let private answer (links: Links) (lane: Lane) (reply: Wire.Frame) : bool =
    if Wire.kind reply = 2 then
        let token = openGranted links lane reply
        if token <> 0 then
            lane.Incoming <- Some reply
            lane.Token <- token
        else
            // No refusal is known here for any protocol, and the guest would wait
            // forever for its reply, so it loses this endpoint instead.
            discardReply links reply
            retireLane lane
        true
    elif acceptable lane reply then
        lane.Incoming <- Some reply
        true
    else
        discardReply links reply
        false

// The route may withdraw a role, so the lane can be closed when it returns.
let private dispatch (links: Links) (lane: Lane) (frame: Wire.Frame) : bool =
    match links.Route with
    | None ->
        lane.Outgoing <- Some frame
        true
    | Some route ->
        match route lane.Channel frame with
        | Some reply ->
            WireIpc.discard frame
            // From here on nothing is read from or sent to the channel itself.
            lane.Direct <- true
            if lane.Open then answer links lane reply
            else
                discardReply links reply
                true
        | None ->
            if lane.Open && not lane.Direct then lane.Outgoing <- Some frame
            else
                // Nobody else can serve a direct lane, so what it names is gone.
                WireIpc.discard frame
                retireLane lane
            true

// False if the guest broke the protocol, or its snapshot could not be copied:
// that message has already left the ring, so it must not be passed over.
let private drainGuest root (links: Links) (lane: Lane) : bool =
    let mutable ok = true
    let mutable more = not lane.TxDone
    while more do
        match lane.Outgoing with
        | Some frame ->
            // A sent buffer leaves our own reference behind; discard drops it.
            if WireIpc.trySend lane.Tx lane.Peer frame then dropOutgoing lane
            else more <- false
        | None ->
            // A route may answer at once, so its reply needs a free place. Until
            // then the guest's requests wait in its ring.
            let room = if links.Route.IsSome then flushIncoming root lane else Feed.Empty
            match room with
            | Feed.Empty ->
                match RingLink.tryRecv lane.Host with
                | Ok None -> more <- false
                | Ok (Some (tag, data)) ->
                    match decodeGuest lane tag data with
                    | Some frame ->
                        ok <- dispatch links lane frame
                        more <- ok && lane.Open
                    | None ->
                        ok <- false
                        more <- false
                | Error _ ->
                    ok <- false
                    more <- false
            | Feed.Blocked -> more <- false
            | _ ->
                ok <- false
                more <- false
    ok

// The peer closing its endpoints ends this lane only, once everything it sent
// has reached the guest's ring. A direct lane outlives its channel: the last reply
// is still delivered, and the next request, which the route refuses, ends it.
let private pumpLane root (links: Links) (lane: Lane) : bool =
    if not lane.Open then true
    elif not (drainGuest root links lane) then false
    elif not lane.Open then true
    else
        // Looked up before the last poll, so messages sent before it are seen.
        if not lane.Direct && endpointReceiverForSend lane.Tx <> lane.Peer then
            lane.TxDone <- true
            dropOutgoing lane
        match feedGuest root lane with
        | Feed.Failed -> false
        | Feed.Blocked -> true
        | Feed.Empty ->
            if lane.TxDone then retireLane lane
            true
        | Feed.Closed ->
            lane.RxDone <- true
            if lane.TxDone then retireLane lane
            true

// ---- bootstrap --------------------------------------------------------------

let private windowVacant sb count =
    vacant sb bootstrapVa (endpointVa - bootstrapVa + int64 count * endpointStride) &&
    vacant sb abiVa 4096L &&
    vacant sb snapshotVa (int64 count * snapshotStride) &&
    vacant sb pixelVa (int64 pixelPages * 4096L)

let private stopped (sb: UserProcess.UserProc) = hasRoot sb && (not sb.Running || sb.InSyscall)

// The endpoints in order, then Ready: at most 16 messages, which the ring holds.
let private announce (host: RingLink.End) (lanes: Lane option[]) count : bool =
    let mutable ok = true
    for i = 0 to count - 1 do
        match lanes.[i] with
        | Some lane when ok ->
            let frame = Environment.BootstrapCodec.encode (Environment.Bootstrap.Grant (lane.Role, lane.Channel))
            ok <- RingLink.trySend host grantTag (encodeGrant frame (tokenOf lane.Slot)) >= 0
        | _ -> ok <- false
    ok && RingLink.trySend host plainTag (encode (Environment.BootstrapCodec.encode Environment.Bootstrap.Ready) 0) >= 0

/// Map exactly the required grants of root into a stopped process: endpoint n is
/// required.[n-1]. On None, every grant already taken from root has been closed
/// and nothing stays mapped. The caller must close the result before it kills
/// the process or revokes its domain. BSP only, as RingLink.
///
/// The domain of the process pays one page, 30 for each endpoint of role 16 or 18,
/// and 563 for the Window endpoint.
///
/// route sees each guest message once, before it is forwarded, with the channel
/// of the endpoint it was written to. It borrows both, and must not wait. Some is
/// a new frame, owned by the link from here on, that answers the guest directly.
/// It also makes the endpoint direct for good: the channel is never read or
/// written again, so the route may close it and still have its reply delivered.
/// After None the message goes to the peer as usual, but an endpoint that is
/// direct, or has no positive peer serial, is disconnected instead.
///
/// A channel attached to a reply becomes one of extraSlots further endpoints,
/// which are never given back. If that fails, whatever the role, the channel is
/// closed for its provider to reclaim and the guest loses the endpoint it asked
/// on. required and extraSlots share 15 endpoints.
///
/// After Ready, Launch.withdraw disconnects every endpoint of the role, including
/// those granted over it. A later Launch.grant is refused.
let create (sb: UserProcess.UserProc) (root: Launch.Root) (required: Environment.Role[])
           (route: (Wire.Channel<unit> -> Wire.Frame -> Wire.Frame option) option) (extraSlots: int) : Links option =
    let count = required.Length
    if count > maxEndpoints || extraSlots < 0 || extraSlots > maxEndpoints - count
       || not (stopped sb) || not (windowVacant sb (count + extraSlots)) then None
    else
        let lanes : Lane option[] = Array.create (count + extraSlots) None
        // The channel that Launch is offering, until accept has taken it.
        let offered : Wire.Channel<unit> option[] = Array.create 1 None

        // GuestInit discards whatever it refuses, but Launch keeps an attachment
        // that was not accepted: that one is only taken off its frame.
        let discard (frame: Wire.Frame) : unit =
            let refused =
                match offered.[0] with
                | Some channel when Wire.kind frame = 2 ->
                    let struct (tx, rx) = WireIpc.endpoints channel
                    let struct (send, receive) = WireIpc.endpoints (Wire.channel<unit> frame)
                    tx = send && rx = receive
                | _ -> false
            if refused then Wire.detach frame |> ignore else WireIpc.discard frame

        // Optional, so that withdrawing one role leaves the others connected. That
        // all of them are present is checked before Ready is announced.
        let bind i : GuestInit.Binding =
            let role = required.[i]
            { Need = { Role = role; Optional = true }
              Bind = fun channel ->
                  match openLane sb (i + 1) role channel route.IsSome with
                  | None -> None
                  | Some lane ->
                      lanes.[i] <- Some lane
                      Some (fun () -> retireRole lanes role.Id) }

        match GuestInit.create (Array.init count bind) discard with
        | None -> None
        | Some state ->
            match openLink sb bootstrapVa with
            | None -> None
            | Some (host, guest) ->
                // As with a transport, false leaves the attachment with the sender.
                // Launch keeps this callback for later grants and withdrawals.
                let accept (frame: Wire.Frame) : bool =
                    match Environment.BootstrapCodec.tryDecode frame with
                    | Some (Environment.Bootstrap.Grant (_, port)) ->
                        if GuestInit.ready state then false
                        else
                            offered.[0] <- Some port
                            let taken = GuestInit.accept state frame
                            offered.[0] <- None
                            taken
                    | Some Environment.Bootstrap.Ready ->
                        not (GuestInit.ready state) && GuestInit.accept state frame && announce host lanes count
                    | Some (Environment.Bootstrap.Withdraw _) -> GuestInit.accept state frame
                    | None -> false

                if openAbiTable sb required && Launch.bootstrap root accept && GuestInit.ready state then
                    Some {
                        Proc = sb
                        BootHost = host
                        BootGuest = guest
                        Init = state
                        Route = route
                        Lanes = lanes
                        Used = count
                        Live = true
                    }
                else
                    GuestInit.close state
                    for i = 0 to count - 1 do
                        match lanes.[i] with
                        | Some lane -> closeLane sb lane
                        | None -> ()
                    closeAbiTable sb
                    closeLink sb host guest
                    None

/// Move what can move in both directions without waiting. Call with the guest
/// stopped, before and after every slice, including the one it exits in. Work
/// that does not fit stays queued for the next call. A peer that closes its
/// endpoints disconnects that lane only. False means the links are unusable (a
/// malformed message on either side or from the route, no memory for a message
/// already taken, or a running or reaped process): stop the guest and close.
let pump (links: Links) : bool =
    let sb = links.Proc
    if not links.Live || not (stopped sb) then false
    else
        // Nothing is defined in this direction of the bootstrap link.
        let mutable ok =
            match RingLink.tryRecv links.BootHost with
            | Ok None -> true
            | _ -> false
        let mutable i = 0
        // Used grows when the route grants an endpoint.
        while ok && i < links.Used do
            match links.Lanes.[i] with
            | Some lane -> ok <- pumpLane sb.Root links lane
            | None -> ()
            i <- i + 1
        ok

/// Close every endpoint, drop undelivered messages and unmap everything. Call
/// before the process is killed or its domain revoked. Idempotent.
let close (links: Links) : unit =
    if links.Live then
        links.Live <- false
        GuestInit.close links.Init
        for i = 0 to links.Lanes.Length - 1 do
            match links.Lanes.[i] with
            | Some lane -> closeLane links.Proc lane
            | None -> ()
        closeAbiTable links.Proc
        closeLink links.Proc links.BootHost links.BootGuest
