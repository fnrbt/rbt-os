module HvLinkGuest

// ============================================================================
// VM link engine, the same code for both sides (layout: hv_link_abi.fs).
//
// One proc owns a Link and makes every call. Slot 1 is used directly, or bound
// to a local endpoint pair. A channel sent on slot 1 takes a fresh slot, which
// pump then bridges to local endpoints on both sides.
//
// The peer is untrusted. Its cursors are checked against private copies, each
// record field is loaded once, and it can only name a fresh slot of its own
// parity. Endpoint and buffer names never enter the shared pages.
//
// Snapshots are received into private copies. How many of them can be alive is
// bounded here, not by the peer: at the bound, records wait in the ring. The host
// keeps up to two released copies of the guest's window, to import only what the
// next frame changes. Any other import may take them.
// ============================================================================

let private requestTimeout = 30000L<ms>
let private proxyRing = 64

let private Fresh = 0
let private Direct = 1
let private Bridged = 2
let private Closed = 3

type private Lane = {
    Own: KPtr       // control page of the half this side writes
    Peer: KPtr
    OwnPage: int    // the same pages as indices into Frames
    PeerPage: int
    mutable State: int
    mutable Status: int             // errno once closed
    mutable Busy: bool              // a request is waiting for its reply
    mutable TxHead: int
    mutable TxTail: int             // last accepted peer tail
    mutable RxTail: int
    mutable RxHead: int             // last accepted peer head
    mutable TxTicket: int
    mutable RxTicket: int
    mutable Snapshot: bool          // our window is in use until SnapshotEnd
    mutable SnapshotEnd: int
    mutable Bulk: bool              // our bulk half is in use until BulkEnd
    mutable BulkEnd: int
    mutable Stalled: bool           // the next record waits for a copy to be released
    // Bridge: frames from the lane go to Tx, frames from Rx go to the lane.
    mutable Tx: SendEndpoint
    mutable Rx: RecvEndpoint
    mutable RequestCtl: EndpointCtl // proxy rings only
    mutable ReplyCtl: EndpointCtl
    mutable Pin: int                // spawn serial of the local peer; 0 = no traffic yet
    mutable ToLocal: Wire.Frame option
    mutable ToLane: Wire.Frame option
    mutable Offered: bool           // the peer has not yet consumed the grant
    mutable OfferEnd: int           // cursor after the grant on slot 1
}

// The last frame of the guest's one window: on the guest what its bulk half still
// holds, on the host an imported copy. See "window frames".
type private WindowBase = {
    mutable Slot: int       // the lane of the Window role; 0 = none, every copy is full
    mutable Width: int      // of the last Open, in pixels
    mutable Height: int
    mutable Opening: bool   // that Open awaits its reply
    mutable Opened: bool
    mutable Waiting: int    // requests without a reply
    mutable RequestEnd: int // guest: cursor after the last request
    mutable Serial: int     // configuration of the last frame; -1 = none
    mutable Accepted: bool  // the provider has accepted that frame
    // Host only: entries of Copies, or -1.
    mutable Latest: int     // the last frame
    mutable Spare: int      // the accepted frame just before it, which differs only in Damage
    mutable Damage: Graphics.Regions option // of the last frame
}

type Link = private {
    Host: bool
    Frames: KPtr[]
    Bulk: KPtr[]            // guest half, then host half; empty without the aperture
    Lanes: Lane[]
    Copies: int[]           // imported buffers: one small per lane, then the large ones
    Window: WindowBase
    mutable BulkSlot: int   // slot whose record last used our bulk half; 0 = none
    mutable Released: bool  // the shared pages may be gone; only Copies is still used
}

let private hasBulk (link: Link) = link.Bulk.Length <> 0

let private control (page: KPtr) (offset: int) : int = kRd32 page (offset * 1<bytes>)
let private setControl (page: KPtr) (offset: int) (value: int) = kWr32 page (offset * 1<bytes>) value
let private peerClosed (lane: Lane) = control lane.Peer HvLinkAbi.closedOffset <> 0

// ---- closing --------------------------------------------------------------------

let private revokeProxies (lane: Lane) =
    if lane.RequestCtl <> 0L<endpointctl> then endpointRevoke lane.RequestCtl |> ignore
    if lane.ReplyCtl <> 0L<endpointctl> then endpointRevoke lane.ReplyCtl |> ignore
    lane.RequestCtl <- 0L<endpointctl>
    lane.ReplyCtl <- 0L<endpointctl>

let private discardPending (pending: Wire.Frame option) =
    match pending with
    | Some frame -> WireIpc.discard frame
    | None -> ()

// After an orderly end the local reader may still drain queued replies, so the
// reply proxy stays until it reaches EOF or the slot is closed explicitly.
let private retire (lane: Lane) (errno: int) =
    if lane.State <> Closed then
        let bridged = lane.State = Bridged
        lane.State <- Closed
        lane.Status <- errno
        setControl lane.Own HvLinkAbi.waitingOffset 0
        dmaWmb ()
        setControl lane.Own HvLinkAbi.closedOffset errno
        let toLocal = lane.ToLocal
        let toLane = lane.ToLane
        lane.ToLocal <- None
        lane.ToLane <- None
        discardPending toLocal
        discardPending toLane
        if bridged then
            endpointCloseSend lane.Tx |> ignore
            endpointCloseRecv lane.Rx |> ignore
        if errno <> HvLinkAbi.errClosed then revokeProxies lane

// ---- cursors --------------------------------------------------------------------

// Load each peer cursor once and accept both or neither.
let private observe (lane: Lane) : bool =
    let head = control lane.Peer HvLinkAbi.headOffset
    let tail = control lane.Peer HvLinkAbi.tailOffset
    if HvLinkAbi.acceptHead lane.RxTail lane.RxHead head && HvLinkAbi.acceptTail lane.TxHead lane.TxTail tail then
        lane.RxHead <- head
        lane.TxTail <- tail
        if lane.Snapshot && HvLinkAbi.consumed lane.SnapshotEnd tail then lane.Snapshot <- false
        if lane.Bulk && HvLinkAbi.consumed lane.BulkEnd tail then lane.Bulk <- false
        true
    else false

// ---- sending --------------------------------------------------------------------

// Copy a held buffer to our own window, or the peer's window to the buffer. Only
// the snapshot's own bytes are touched, never the rest of the buffer's capacity.
// Each buffer lookup checks ownership under the IPC lock and can trap on LAPIC
// access in a VM, so look up once per contiguous span, not per page. The caller's
// reference to the snapshot pins its pages, so the span stays valid after the
// lookup drops the lock.
let private copySnapshot (link: Link) (lane: Lane) (buffer: int) (bytes: int) (toWindow: bool) : bool =
    let large = HvLinkAbi.isBulk bytes
    let pages = if large then link.Bulk else link.Frames
    let first =
        if large then HvLinkAbi.bulkPage (link.Host = toWindow)
        elif toWindow then lane.OwnPage + 1
        else lane.PeerPage + 1
    let mutable offset = 0
    let mutable ok = true
    while ok && offset < bytes do
        let rest = bytes - offset
        // Whole pages unless last. An invalid span fails the copy.
        let span = if rest <= HvLinkAbi.pageSize then rest else min rest (bufSpan buffer offset)
        let mutable local = if span <= 0 then kptrNull else bufAtPtr buffer offset span
        if kIsNull local then ok <- false
        else
            let stop = offset + span
            while offset < stop do
                let count = min HvLinkAbi.pageSize (stop - offset)
                let window = pages.[first + offset / HvLinkAbi.pageSize]
                if toWindow then kCopy window local (count * 1<bytes>)
                else kCopy local window (count * 1<bytes>)
                local <- kAdd local (count * 1<bytes>)
                offset <- offset + count
    ok

// Only with room for the record. The cursor store publishes everything before it.
let private publish (lane: Lane) (frame: Wire.Frame) (ticket: int) (snapshot: int) (grant: int) =
    let kind = Wire.kind frame
    let slot = kAdd lane.Own (HvLinkAbi.slotOffset lane.TxHead * 1<bytes>)
    let payload = kAdd slot (HvLinkAbi.payloadOffset * 1<bytes>)
    setControl slot 0 kind
    setControl slot HvLinkAbi.lengthOffset (HvLinkAbi.recordLength (Wire.count frame) kind)
    setControl slot HvLinkAbi.ticketOffset ticket
    setControl slot HvLinkAbi.snapshotOffset snapshot
    let trailer = WireIpc.writeFrame payload frame
    if kind = HvLinkAbi.movedChannel then
        kWr32 payload trailer grant
        kWr32 payload (trailer + 4<bytes>) ticket
    if ticket <> 0 then lane.TxTicket <- ticket
    dmaWmb ()
    lane.TxHead <- lane.TxHead + 1
    setControl lane.Own HvLinkAbi.headOffset lane.TxHead

// The peer closed the bootstrap slot without taking the grant of this lane.
let private grantLost (link: Link) (lane: Lane) =
    let carrier = link.Lanes.[HvLinkAbi.bootstrapSlot - 1]
    let ended = peerClosed carrier
    lane.Offered && ended && observe carrier && not (HvLinkAbi.consumed lane.OfferEnd carrier.TxTail)

// Closing a lane on this side does not free the bulk half, because the peer
// still reads the records sent before. It is free once the peer has consumed
// the record, or can no longer read it.
let private bulkFree (link: Link) : bool =
    if link.BulkSlot <> 0 then
        let lane = link.Lanes.[link.BulkSlot - 1]
        let ended = peerClosed lane
        observe lane |> ignore
        if not lane.Bulk || ended || grantLost link lane then link.BulkSlot <- 0
    link.BulkSlot = 0

// ---- window frames ----------------------------------------------------------------
// Only this side writes its bulk half, so after a window frame was accepted, its
// base (the window's own pixels) is still there. If the next bulk snapshot is a
// frame of the same window, only its damaged pixels and everything behind the
// base are copied. The peer still takes a complete snapshot and cannot tell.
// Any doubt means a full copy. A reply only permits reuse; it is never a source
// of pixels or geometry.
//
// The host does the same in the other direction, but the guest can change its bulk
// half at any time. So the base comes only from the host's private copy of the last
// accepted frame, and the bulk half supplies the damage and what is behind the base.

let private forgetBase (w: WindowBase) =
    w.Serial <- -1
    w.Accepted <- false
    w.Latest <- -1
    w.Spare <- -1
    w.Damage <- None

// Slot 0 means that no lane carries the Window role.
let private assignWindow (w: WindowBase) (slot: int) =
    forgetBase w
    w.Slot <- slot
    w.Opening <- false
    w.Opened <- false
    w.Waiting <- 0

// A damage box packs x0, y0, x1, y1 as unsigned 16-bit words, lowest first.
let private regionBox (q: Graphics.Regions) (i: int) : int64 =
    match i with
    | 0 -> q.A
    | 1 -> q.B
    | 2 -> q.C
    | 3 -> q.D
    | _ -> q.E

let private corner (box: int64) (i: int) : int = int (box >>> (16 * i)) &&& 65535

// Pixels in the boxes, or 0 if the compositor would refuse them (gpuDecodeDamage).
let private regionArea (q: Graphics.Regions) (width: int) (height: int) : int =
    let mutable valid = q.A <> 0L
    let mutable finished = false
    let mutable area = 0
    for i = 0 to 4 do
        let box = regionBox q i
        if box = 0L then finished <- true
        elif valid then
            let w = corner box 2 - corner box 0
            let h = corner box 3 - corner box 1
            valid <- not finished && w > 0 && h > 0 && corner box 2 <= width && corner box 3 <= height
            if valid then area <- area + w * h
    if valid then area else 0

// Copy snapshot bytes [first, last) between local and the bulk half, or from
// source to local if source is not null. Both pointers map offset start.
let private copyRange (link: Link) (local: KPtr) (source: KPtr) (toWindow: bool) (start: int) (first: int) (last: int) =
    if not (kIsNull source) then
        if first < last then
            let within = (first - start) * 1<bytes>
            kCopy (kAdd local within) (kAdd source within) ((last - first) * 1<bytes>)
    else
        let page = HvLinkAbi.bulkPage (link.Host = toWindow)
        let mutable offset = first
        while offset < last do
            let within = offset % HvLinkAbi.pageSize
            let count = min (HvLinkAbi.pageSize - within) (last - offset)
            let window = kAdd link.Bulk.[page + offset / HvLinkAbi.pageSize] (within * 1<bytes>)
            let inner = kAdd local ((offset - start) * 1<bytes>)
            if toWindow then kCopy window inner (count * 1<bytes>)
            else kCopy inner window (count * 1<bytes>)
            offset <- offset + count

// Copy the boxes, which regionArea has checked, and all bytes behind the base:
// between buffer and the bulk half, or from the buffer source if that is not 0.
// One lookup in each buffer per contiguous span, as in copySnapshot.
let private copyRegions (link: Link) (q: Graphics.Regions) (buffer: int) (source: int) (bytes: int) (toWindow: bool) : bool =
    let stride = link.Window.Width * 4
    let size = stride * link.Window.Height
    let mutable start = 0
    let mutable ok = true
    while ok && start < bytes do
        let available = if source = 0 then bufSpan buffer start else min (bufSpan buffer start) (bufSpan source start)
        let span = min (bytes - start) available
        let local = if span <= 0 then kptrNull else bufAtPtr buffer start span
        let other = if source = 0 || kIsNull local then kptrNull else bufAtPtr source start span
        if kIsNull local || (source <> 0 && kIsNull other) then ok <- false
        else
            let stop = start + span
            for i = 0 to 4 do
                let box = regionBox q i
                // The rows of this box that touch the span; none for an unused box.
                let top = max (corner box 1) (start / stride)
                let bottom = min (corner box 3) ((stop + stride - 1) / stride)
                for row = top to bottom - 1 do
                    let offset = row * stride
                    copyRange link local other toWindow start (max start (offset + corner box 0 * 4))
                              (min stop (offset + corner box 2 * 4))
            copyRange link local other toWindow start (max start size) stop
            start <- stop
    ok

// One box for the whole base.
let private wholeBase (w: WindowBase) (q: Graphics.Regions) : Graphics.Regions =
    let whole : Graphics.Regions =
        { q with A = (int64 w.Width <<< 32) ||| (int64 w.Height <<< 48); B = 0L; C = 0L; D = 0L; E = 0L }
    whole

// The boxes of old, without those that lie within a single box of next.
let private uncovered (old: Graphics.Regions) (next: Graphics.Regions) : Graphics.Regions =
    let keep (box: int64) : int64 =
        let mutable covered = false
        for i = 0 to 4 do
            let over = regionBox next i
            if corner over 0 <= corner box 0 && corner over 1 <= corner box 1 &&
               corner over 2 >= corner box 2 && corner over 3 >= corner box 3 then covered <- true
        if covered then 0L else box
    let rest : Graphics.Regions =
        { old with A = keep old.A; B = keep old.B; C = keep old.C; D = keep old.D; E = keep old.E }
    rest

// The regions of a frame that holds the whole base of the open window. Such a
// frame always takes the bulk half: see windowRequested.
let private windowRegions (w: WindowBase) (frame: Wire.Frame) (bytes: int) : Graphics.Regions option =
    if not w.Opened || bytes < w.Width * w.Height * 4 then None
    else
        match Graphics.RequestCodec.tryDecode frame with
        | Some (Graphics.PresentRegions q) when q.Sid = 0 && q.Serial >= 0 -> Some q
        | Some (Graphics.ReplaceRegions q) when q.Sid = 0 && q.Serial >= 0 -> Some q
        | Some (Graphics.PlaceRegions q) when q.Sid = 0 && q.Serial >= 0 -> Some q
        | _ -> None

let private reusesBase (w: WindowBase) (q: Graphics.Regions) : bool =
    let area = if w.Accepted && q.Serial = w.Serial then regionArea q w.Width w.Height else 0
    area > 0 && area < w.Width * w.Height

// After each request on the window's lane. The copy of its snapshot has already
// dealt with the base of a frame. The adapter forwards only Open and Destroy
// without one, and both end the window known so far.
let private windowRequested (w: WindowBase) (lane: Lane) (frame: Wire.Frame) =
    w.Waiting <- w.Waiting + 1
    w.RequestEnd <- lane.TxHead
    if Wire.kind frame = HvLinkAbi.plain then
        forgetBase w
        w.Opening <- false
        w.Opened <- false
        match Graphics.RequestCodec.tryDecode frame with
        // The provider's limits. The base must be too large for a lane's window.
        | Some (Graphics.Open spec) when spec.W >= 1 && spec.W <= 1920 && spec.H >= 1 && spec.H <= 1080 &&
                                         HvLinkAbi.isBulk (spec.W * spec.H * 4) ->
            w.Width <- spec.W
            w.Height <- spec.H
            w.Opening <- true
        | _ -> ()

// After each response on the window's lane, whose cursors are then fresh. A reply
// counts only if it can answer nothing but the last request. The guest also checks
// that the peer has read that request. The host has read it itself.
let private windowAnswered (w: WindowBase) (host: bool) (lane: Lane) (frame: Wire.Frame) =
    match EnvWindow.ResponseCodec.tryDecode frame with
    | Some (EnvWindow.Event _) -> ()
    | response ->
        let value =
            match response with
            | Some (EnvWindow.Reply value) -> value
            | _ -> -1
        let ordered = w.Waiting = 1 && (host || HvLinkAbi.consumed w.RequestEnd lane.TxTail)
        if w.Waiting > 0 then w.Waiting <- w.Waiting - 1
        if w.Opening then
            w.Opening <- false
            w.Opened <- ordered && value = 0
        if ordered && w.Serial >= 0 && (value = 1 || value = 2) then w.Accepted <- true
        else forgetBase w

// After each frame sent or received. The guest sends the requests.
let private windowPassed (link: Link) (index: int) (frame: Wire.Frame) (sent: bool) =
    if link.Window.Slot = index + 1 then
        if sent = link.Host then windowAnswered link.Window link.Host link.Lanes.[index] frame
        else windowRequested link.Window link.Lanes.[index] frame

let private sendSnapshot (link: Link) (index: int) (frame: Wire.Frame) (buffer: int) (ticket: int) : int =
    let lane = link.Lanes.[index]
    let bytes = bufLen buffer
    let large = HvLinkAbi.isBulk bytes
    if not (HvLinkAbi.validSnapshotIn (hasBulk link) bytes) then HvLinkAbi.errMessageSize
    elif (if large then not (bulkFree link) else lane.Snapshot) then 0
    else
        let window = link.Window
        // The host's window state describes what it received, not its bulk half.
        let ours = not link.Host && window.Slot = index + 1
        let regions = if ours then windowRegions window frame bytes else None
        let reuse =
            match regions with
            | Some q -> reusesBase window q
            | None -> false
        // Before the first byte changes, whichever lane writes.
        if not link.Host && (large || ours) then forgetBase window
        let copied =
            match regions with
            | Some q when reuse -> copyRegions link q buffer 0 bytes true
            | _ -> copySnapshot link lane buffer bytes true
        if not copied then HvLinkAbi.errFault
        else
            publish lane frame ticket bytes 0
            if large then
                link.BulkSlot <- index + 1
                lane.Bulk <- true
                lane.BulkEnd <- lane.TxHead
            else
                lane.Snapshot <- true
                lane.SnapshotEnd <- lane.TxHead
            match regions with
            | Some q -> window.Serial <- q.Serial
            | None -> ()
            1

let private freshSlot (link: Link) : int =
    let mutable found = 0
    let mutable slot = HvLinkAbi.bootstrapSlot + 1
    while found = 0 && slot <= link.Lanes.Length do
        let lane = link.Lanes.[slot - 1]
        if lane.State = Fresh && HvLinkAbi.publishes link.Host slot && not (peerClosed lane) then found <- slot
        slot <- slot + 1
    found

// The serial on the far side of a local pair, or 0 unless both halves are ours
// and lead to the same live proc.
let private pairPeer (tx: SendEndpoint) (rx: RecvEndpoint) : int =
    let peer = endpointReceiverForSend tx
    if peer > 0 && endpointSenderForRecv rx = peer then peer else 0

let private bridge (lane: Lane) (tx: SendEndpoint) (rx: RecvEndpoint) (peer: int) =
    lane.Tx <- tx
    lane.Rx <- rx
    lane.Pin <- peer
    lane.State <- Bridged

// Whether the host offers the Window role (WindowGuest.role) with this frame. Only
// the host's own grant says which lane is the window's, never the guest.
let private grantsWindow (link: Link) (frame: Wire.Frame) : bool =
    if not link.Host || not (hasBulk link) then false
    else
        match Environment.BootstrapCodec.tryDecode frame with
        | Some (Environment.Bootstrap.Grant (role, _)) -> role.Id = 20 && role.Version = 1 && role.Rights = 1
        | _ -> false

let private sendChannel (link: Link) (lane: Lane) (frame: Wire.Frame) (send: int64) (receive: int64) (ticket: int) : int =
    let tx = send * 1L<sendendpoint>
    let rx = receive * 1L<recvendpoint>
    let peer = pairPeer tx rx
    let slot = freshSlot link
    if peer = 0 then HvLinkAbi.errInvalid
    elif slot = 0 then HvLinkAbi.errNoSlot
    else
        let offered = link.Lanes.[slot - 1]
        publish lane frame ticket 0 (HvLinkAbi.grantWord slot)
        // Needs the attachment. A new grant ends the reuse for an earlier one.
        if grantsWindow link frame then assignWindow link.Window slot
        Wire.detach frame |> ignore
        bridge offered tx rx peer
        offered.Offered <- true
        offered.OfferEnd <- lane.TxHead
        1

// 1 = sent, 0 = no room yet, negative = this frame can never be sent. Unless
// it returns 1, the frame keeps its attachment.
let private sendFrame (link: Link) (index: int) (frame: Wire.Frame) : int =
    let lane = link.Lanes.[index]
    let kind = Wire.kind frame
    let length = HvLinkAbi.recordLength (Wire.count frame) kind
    if not (HvLinkAbi.validLength kind length) || not (HvLinkAbi.validId (Wire.id frame)) then HvLinkAbi.errInvalid
    elif peerClosed lane then HvLinkAbi.errClosed
    elif not (observe lane) then
        retire lane HvLinkAbi.errProtocol
        HvLinkAbi.errProtocol
    elif not (HvLinkAbi.hasRoom lane.TxHead lane.TxTail) then 0
    else
        let ticket = HvLinkAbi.nextTicket lane.TxTicket
        let sent =
            match Wire.attachment frame with
            | Wire.Empty ->
                publish lane frame 0 0 0
                1
            | _ when ticket = 0 -> HvLinkAbi.errOverflow
            | Wire.Shared buffer -> sendSnapshot link index frame (WireIpc.handle buffer) ticket
            | Wire.Moved (send, receive) ->
                if index + 1 <> HvLinkAbi.bootstrapSlot then HvLinkAbi.errNested
                else sendChannel link lane frame send receive ticket
        if sent = 1 then windowPassed link index frame true
        sent

// ---- receiving --------------------------------------------------------------------

// Free an imported buffer that has no user left. The link holds a reference of
// its own until then, so no receiver is ever the sole owner: it cannot freeze the
// buffer, which would make the handle look dead and free the credit too early.
let private reclaim (link: Link) (entry: int) : bool =
    let buffer = link.Copies.[entry]
    if buffer <> 0 then
        let refs = bufRefs buffer
        if refs = 0 then link.Copies.[entry] <- 0
        elif refs = 1 then
            link.Copies.[entry] <- 0
            bufRelease buffer
    link.Copies.[entry] = 0

// Free what receivers have released since the last pump, except the window frames
// that the next import can use. An idle call only reads one count per live copy;
// the buffer lock is taken only to free one.
let private reclaimAll (link: Link) =
    let w = link.Window
    if w.Slot <> 0 && link.Lanes.[w.Slot - 1].State = Closed then forgetBase w
    for entry = 0 to link.Copies.Length - 1 do
        if entry <> w.Latest && entry <> w.Spare then reclaim link entry |> ignore

// Whether no receiver uses the buffer of this entry, so that only the link has it.
let private unheld (link: Link) (entry: int) : bool =
    link.Copies.[entry] = 0 || bufRefs link.Copies.[entry] <= 1

// The entry of Copies for the next import, or -1 while all are in use. Two large
// ones let a receiver keep the previous snapshot while it takes the next. A kept
// window frame does not hold back an import, but the last one is taken last.
let private copyEntry (link: Link) (index: int) (bytes: int) : int =
    if not (HvLinkAbi.isBulk bytes) then (if reclaim link index then index else -1)
    else
        let latest = link.Window.Latest
        let mutable found = -1
        for entry = link.Lanes.Length to link.Copies.Length - 1 do
            if entry <> latest && unheld link entry then found <- entry
        if found < 0 && latest >= 0 && unheld link latest then latest else found

// The buffer for an import into an unheld entry, or 0 without memory. The window's
// lane overwrites its own earlier frame if that is large enough. Any other buffer
// is freed first, so there are never more than Copies has room for.
let private importBuffer (link: Link) (ours: bool) (bytes: int) (entry: int) : int =
    let w = link.Window
    let kept = entry = w.Latest || entry = w.Spare
    if ours && kept && bufCap link.Copies.[entry] >= bytes then bufSetLen link.Copies.[entry] bytes
    else
        if entry = w.Latest then forgetBase w
        elif entry = w.Spare then w.Spare <- -1
        reclaim link entry |> ignore
        link.Copies.[entry] <- (if HvLinkAbi.isBulk bytes then bufAllocTry bytes else bufAllocFrameTry bytes)
    link.Copies.[entry]

// Import a frame that changes only the boxes of q in the last accepted one. First
// bring the buffer up to that frame, from its private copy alone.
let private importRegions (link: Link) (q: Graphics.Regions) (buffer: int) (bytes: int) (entry: int) : bool =
    let w = link.Window
    let missing =
        match w.Damage with
        | Some last when entry = w.Spare -> uncovered last q
        | _ -> wholeBase w q
    (entry = w.Latest || copyRegions link missing buffer link.Copies.[w.Latest] (w.Width * w.Height * 4) false) &&
    copyRegions link q buffer 0 bytes false

// The link's reference stays in Copies and the frame gets one of its own, but only
// after the copy: until then the link is the sole owner. The frame has to name the
// buffer earlier, because it does not decode without one.
let private importSnapshot (link: Link) (index: int) (frame: Wire.Frame) (bytes: int) (entry: int) : int =
    let w = link.Window
    let ours = link.Host && w.Slot = index + 1
    let buffer = importBuffer link ours bytes entry
    if buffer = 0 then HvLinkAbi.errNoMemory
    else
        Wire.attachBuffer frame (WireIpc.share buffer)
        let regions = if ours then windowRegions w frame bytes else None
        let front = w.Latest
        let reuse =
            match regions with
            | Some q -> front >= 0 && reusesBase w q
            | None -> false
        let copied =
            match regions with
            | Some q when reuse -> importRegions link q buffer bytes entry
            | _ -> copySnapshot link link.Lanes.[index] buffer bytes false
        if ours then forgetBase w
        if not copied then
            Wire.detach frame |> ignore
            reclaim link entry |> ignore
            HvLinkAbi.errFault
        else
            bufRetain buffer
            match regions with
            | Some q when regionArea q w.Width w.Height > 0 ->
                w.Serial <- q.Serial
                w.Latest <- entry
                w.Damage <- regions
                // An update in place leaves the other copy two frames behind.
                if reuse && entry <> front then w.Spare <- front
            | _ -> ()
            0

// The local user gets one half of two new rings; the bridge keeps the others.
let private importChannel (link: Link) (frame: Wire.Frame) (grant: int) : int =
    let slot = HvLinkAbi.grantedSlot link.Host link.Lanes.Length grant
    if slot = 0 || link.Lanes.[slot - 1].State <> Fresh then HvLinkAbi.errProtocol
    else
        let struct (requestCtl, requestTx, requestRx) = endpointCreate proxyRing
        let struct (replyCtl, replyTx, replyRx) = endpointCreate proxyRing
        let lane = link.Lanes.[slot - 1]
        lane.RequestCtl <- requestCtl
        lane.ReplyCtl <- replyCtl
        if requestCtl = 0L<endpointctl> || replyCtl = 0L<endpointctl> then
            retire lane HvLinkAbi.errNoMemory
            HvLinkAbi.errNoMemory
        else
            bridge lane replyTx requestRx 0
            Wire.attachChannel frame (WireIpc.pair<unit> requestTx replyRx)
            0

// Take one frame. Records sent before the peer closed are still delivered. Any
// error closes the lane without consuming the record, so the peer can tell that
// a channel offered in it was never accepted. A snapshot that has to wait for an
// earlier copy stays in the ring, and its record is loaded and checked again.
let private receiveFrame (link: Link) (index: int) (channels: bool) : Wire.Frame option =
    let lane = link.Lanes.[index]
    // Before the cursors, so that a final record is not missed.
    let ended = peerClosed lane
    lane.Stalled <- false
    if not (observe lane) then
        retire lane HvLinkAbi.errProtocol
        None
    elif lane.RxHead = lane.RxTail then
        if ended then retire lane HvLinkAbi.errClosed
        None
    else
        dmaRmb ()
        let slot = kAdd lane.Peer (HvLinkAbi.slotOffset lane.RxTail * 1<bytes>)
        let payload = kAdd slot (HvLinkAbi.payloadOffset * 1<bytes>)
        let kind = control slot 0
        let length = control slot HvLinkAbi.lengthOffset
        let ticket = control slot HvLinkAbi.ticketOffset
        let snapshot = control slot HvLinkAbi.snapshotOffset
        let valid =
            HvLinkAbi.validRecordIn (hasBulk link) kind length ticket snapshot &&
            (ticket = 0 || HvLinkAbi.ticketAfter lane.RxTicket ticket)
        let entry = if valid && kind = HvLinkAbi.sharedBuffer then copyEntry link index snapshot else 0
        if not valid then
            retire lane HvLinkAbi.errProtocol
            None
        elif entry < 0 then
            lane.Stalled <- true
            None
        else
            // From here on only the private copies are used.
            let frame = WireIpc.readFrame payload (HvLinkAbi.recordWords length kind)
            let status =
                if not (HvLinkAbi.validId (Wire.id frame)) then HvLinkAbi.errProtocol
                elif kind = HvLinkAbi.sharedBuffer then importSnapshot link index frame snapshot entry
                elif kind = HvLinkAbi.movedChannel then
                    let grant = control payload (length - 8)
                    let copy = control payload (length - 4)
                    if copy <> ticket || index + 1 <> HvLinkAbi.bootstrapSlot then HvLinkAbi.errProtocol
                    // endpointIntroduce refuses a pair whose far side is the
                    // introducer, so a proxy pair cannot be forwarded.
                    elif not channels then HvLinkAbi.errNested
                    else importChannel link frame grant
                else 0
            if status <> 0 then
                retire lane status
                None
            else
                if ticket <> 0 then lane.RxTicket <- ticket
                dmaWmb ()
                lane.RxTail <- lane.RxTail + 1
                setControl lane.Own HvLinkAbi.tailOffset lane.RxTail
                windowPassed link index frame false
                Some frame

// ---- bridging ---------------------------------------------------------------------

// The peer is fixed by the first message in either direction. Until then the
// user halves of a proxy pair may be moved to another proc, one at a time.
let private admits (lane: Lane) (serial: int) : bool =
    serial > 0 && (lane.Pin = 0 || lane.Pin = serial)

// A channel whose grant was still unread when slot 1 died has no user.
let private checkOffer (link: Link) (lane: Lane) =
    let carrier = link.Lanes.[HvLinkAbi.bootstrapSlot - 1]
    let ended = peerClosed carrier || (carrier.State = Closed && carrier.Status <> HvLinkAbi.errClosed)
    if not (observe carrier) then retire carrier HvLinkAbi.errProtocol
    if HvLinkAbi.consumed lane.OfferEnd carrier.TxTail then lane.Offered <- false
    elif ended then retire lane HvLinkAbi.errClosed

// At most one frame each way, and at most one held back each way.
let private pumpLane (link: Link) (index: int) : bool =
    let lane = link.Lanes.[index]
    let mutable moved = false
    if lane.Offered then checkOffer link lane
    // Sampled before reading Rx: a peer that has gone sends nothing more.
    let reader = if lane.State = Bridged then endpointReceiverForSend lane.Tx else 0
    // Between the two moves of a proxy pair, messages wait where they are.
    let author = if lane.State = Bridged && lane.Pin = 0 then endpointSenderForRecv lane.Rx else 0
    let split = reader > 0 && author > 0 && author <> reader

    if lane.State = Bridged && lane.ToLocal.IsNone then lane.ToLocal <- receiveFrame link index false
    if lane.State = Bridged && not split then
        match lane.ToLocal with
        | None -> ()
        | Some frame ->
            let gone = reader <= 0
            if not gone && not (admits lane reader) then retire lane HvLinkAbi.errInvalid
            elif gone || WireIpc.trySend lane.Tx reader frame then
                if not gone then lane.Pin <- reader
                // A shared buffer now has the receiver's own reference.
                lane.ToLocal <- None
                WireIpc.discard frame
                moved <- true

    if lane.State = Bridged && not split && lane.ToLane.IsNone then
        let length = endpointTryRecv lane.Rx
        if length >= 0 then
            // The queued body prevents a move, so this is the frame's author.
            let sender = endpointSenderForRecv lane.Rx
            if not (admits lane sender) then retire lane HvLinkAbi.errInvalid
            else
                lane.Pin <- sender
                lane.ToLane <- WireIpc.receive lane.Rx length
                if lane.ToLane.IsNone then retire lane HvLinkAbi.errInvalid
        elif length = ENDPOINT_CLOSED || reader <= 0 then retire lane HvLinkAbi.errClosed
    if lane.State = Bridged then
        match lane.ToLane with
        | None -> ()
        | Some frame ->
            let sent = sendFrame link index frame
            // After a close by the peer, keep draining what it sent before.
            if sent = 1 || sent = HvLinkAbi.errClosed then
                lane.ToLane <- None
                WireIpc.discard frame
                moved <- true
            elif sent < 0 then retire lane sent
    moved

let private pumpOnce (link: Link) : bool =
    reclaimAll link
    let mutable moved = false
    for i = 0 to link.Lanes.Length - 1 do
        if link.Lanes.[i].State = Bridged && pumpLane link i then moved <- true
    moved

// ---- construction -------------------------------------------------------------------

/// frames holds HvLinkAbi.lanePages zeroed pages per lane, in GPA order. bulk is
/// empty, or holds the HvLinkAbi.bulkFrames pages of the aperture in GPA order.
/// The host announces the aperture here, so call this before the guest runs.
let internal makeWithBulk (host: bool) (frames: KPtr[]) (bulk: KPtr[]) : Link =
    let lane index : Lane =
        let own = HvLinkAbi.halfPage host index
        let peer = HvLinkAbi.halfPage (not host) index
        { Own = frames.[own]; Peer = frames.[peer]; OwnPage = own; PeerPage = peer
          State = (if index + 1 = HvLinkAbi.bootstrapSlot then Direct else Fresh)
          Status = 0; Busy = false
          TxHead = 0; TxTail = 0; RxTail = 0; RxHead = 0; TxTicket = 0; RxTicket = 0
          Snapshot = false; SnapshotEnd = 0; Bulk = false; BulkEnd = 0; Stalled = false
          Tx = 0L<sendendpoint>; Rx = 0L<recvendpoint>
          RequestCtl = 0L<endpointctl>; ReplyCtl = 0L<endpointctl>; Pin = 0
          ToLocal = None; ToLane = None; Offered = false; OfferEnd = 0 }
    if bulk.Length <> 0 && bulk.Length <> HvLinkAbi.bulkFrames then kernelPanic "HV: bad bulk aperture"
    let lanes = Array.init (frames.Length / HvLinkAbi.lanePages) lane
    if host && bulk.Length <> 0 then
        setControl lanes.[0].Own HvLinkAbi.bulkOffset HvLinkAbi.bulkMagic
    let window : WindowBase =
        { Slot = 0; Width = 0; Height = 0; Opening = false; Opened = false
          Waiting = 0; RequestEnd = 0; Serial = -1; Accepted = false
          Latest = -1; Spare = -1; Damage = None }
    { Host = host; Frames = frames; Bulk = bulk; Lanes = lanes
      Copies = Array.zeroCreate (lanes.Length + HvLinkAbi.bulkCopies); Window = window; BulkSlot = 0
      Released = false }

/// A link without the bulk aperture.
let internal make (host: bool) (frames: KPtr[]) : Link =
    let none : KPtr[] = Array.zeroCreate 0
    makeWithBulk host frames none

/// Guest side, over the mapped aperture. None for a bad argument, or if this
/// side already used the link: its cursors cannot be resumed. The bulk aperture
/// is used if the host announces it, and must then be mapped as well.
let openLink (basePtr: KPtr) (laneCount: int) : Link option =
    if kIsNull basePtr || (int64 basePtr &&& 4095L) <> 0L || not (HvLinkAbi.validLaneCount laneCount) then None
    else
        let frames : KPtr[] = Array.zeroCreate (laneCount * HvLinkAbi.lanePages)
        for i = 0 to frames.Length - 1 do
            frames.[i] <- kAdd basePtr (i * HvLinkAbi.pageSize * 1<bytes>)
        let mutable unused = true
        for i = 0 to laneCount - 1 do
            let own = frames.[HvLinkAbi.halfPage false i]
            if control own HvLinkAbi.headOffset <> 0 || control own HvLinkAbi.tailOffset <> 0 ||
               control own HvLinkAbi.closedOffset <> 0 then unused <- false
        if not unused then None
        else
            let announced = control frames.[HvLinkAbi.halfPage true 0] HvLinkAbi.bulkOffset = HvLinkAbi.bulkMagic
            let bulk : KPtr[] = Array.zeroCreate (if announced then HvLinkAbi.bulkFrames else 0)
            for i = 0 to bulk.Length - 1 do
                bulk.[i] <- kAdd basePtr ((HvLinkAbi.bulkStart + i * HvLinkAbi.pageSize) * 1<bytes>)
            Some (makeWithBulk false frames bulk)

// ---- operations --------------------------------------------------------------------

let private isDirect (link: Link) (slot: int) =
    slot >= 1 && slot <= link.Lanes.Length && link.Lanes.[slot - 1].State = Direct &&
    not link.Lanes.[slot - 1].Busy

/// Send on a direct slot. A channel is moved and detached only on true. A
/// buffer is copied, and the caller keeps its reference. False leaves the frame
/// as it was: the lane or its snapshot window is full, or it cannot be sent.
let trySend (link: Link) (slot: int) (frame: Wire.Frame) : bool =
    isDirect link slot && sendFrame link (slot - 1) frame = 1

/// Receive on a direct slot. The caller owns any attachment. The link keeps its
/// own reference to a received buffer, so the caller cannot freeze it, and its
/// pages are freed by a later pump, receive, release or drained, not by the
/// caller's release of its reference. A received channel is served by pump, so its user must not block the proc that
/// owns the link.
let tryRecv (link: Link) (slot: int) : Wire.Frame option =
    if isDirect link slot then receiveFrame link (slot - 1) true else None

/// Hand a direct slot to pump. Takes the pair only on true.
let internal bind (link: Link) (slot: int) (tx: SendEndpoint) (rx: RecvEndpoint) : bool =
    let peer = if isDirect link slot then pairPeer tx rx else 0
    if peer > 0 then bridge link.Lanes.[slot - 1] tx rx peer
    peer > 0

/// Guest side: name the granted channel that carries the Window role, so that its
/// frames may reuse the pixels still in the bulk half. Call it while the caller
/// holds both halves, before their first use. If no unused lane belongs to exactly
/// this pair, every snapshot is still copied in full.
let internal bindWindow (link: Link) (channel: Wire.Channel<unit>) : unit =
    let struct (tx, rx) = WireIpc.endpoints channel
    // Both are 0 unless the calling proc holds that half.
    let request = endpointSendChannel tx
    let reply = endpointRecvChannel rx
    let w = link.Window
    assignWindow w 0
    if not link.Host && hasBulk link && request <> 0L && reply <> 0L then
        for i = 0 to link.Lanes.Length - 1 do
            let lane = link.Lanes.[i]
            if lane.State = Bridged && lane.Pin = 0 &&
               int64 lane.RequestCtl = request && int64 lane.ReplyCtl = reply then w.Slot <- i + 1

/// Move bridged frames without blocking. False once slot 1 and every channel
/// have closed; an unread final frame keeps a direct slot 1 open.
let pump (link: Link) : bool =
    let mutable passes = 0
    while passes < HvLinkAbi.slotCount && pumpOnce link do passes <- passes + 1
    let mutable live = false
    for i = 0 to link.Lanes.Length - 1 do
        let state = link.Lanes.[i].State
        if state = Direct || state = Bridged then live <- true
    live

// No nonce ties a reply to its request, so a timeout has to close the slot.
let private request (link: Link) (slot: int) (frame: Wire.Frame) : Wire.Frame option =
    if not (trySend link slot frame) then None
    else
        let lane = link.Lanes.[slot - 1]
        let deadline = deadlineInMs requestTimeout
        // A stalled record is already unread: retry it on the timer, do not spin.
        let ready () =
            not lane.Stalled &&
            (peerClosed lane || control lane.Peer HvLinkAbi.headOffset <> lane.RxTail)
        let mutable reply : Wire.Frame option = None
        lane.Busy <- true
        while reply.IsNone && lane.State = Direct do
            reply <- receiveFrame link (slot - 1) true
            if reply.IsNone && lane.State = Direct then
                if deadlinePassed deadline then retire lane HvLinkAbi.errTimedOut
                elif pumpOnce link then procCheckpoint () |> ignore
                else
                    // The peer has no doorbell to ring: recheck every millisecond.
                    setControl lane.Own HvLinkAbi.waitingOffset 1
                    cpuMfence ()
                    waitUntil ready (deadlineEarliest deadline (deadlineInMs 1L<ms>)) |> ignore
                    if lane.State = Direct then setControl lane.Own HvLinkAbi.waitingOffset 0
        lane.Busy <- false
        reply

/// Typed access to a direct slot. Request blocks, pumping the other slots, and
/// returns None if it was not sent, the slot closed, or no reply came in 30 s.
let transport (link: Link) (slot: int) : Wire.Transport =
    { Send = (fun frame -> trySend link slot frame)
      Request = (fun frame -> request link slot frame)
      Discard = WireIpc.discard }

/// Close a slot for good and release everything it holds locally. Idempotent.
let close (link: Link) (slot: int) : unit =
    if slot >= 1 && slot <= link.Lanes.Length then
        let lane = link.Lanes.[slot - 1]
        retire lane HvLinkAbi.errClosed
        revokeProxies lane
        // A closed window needs no kept frames.
        if link.Window.Slot = slot then reclaimAll link

/// Close every slot and free the imported buffers that have no other user.
/// Idempotent, and no later call touches the shared pages. Freeing them is up to
/// the host mapper. A buffer still in use keeps the link's reference, so that its
/// receiver cannot freeze it out of the accounting: the owner then polls drained.
/// If every received buffer was already released, there is nothing to poll for.
let release (link: Link) : unit =
    for slot = 1 to link.Lanes.Length do close link slot
    link.Released <- true
    reclaimAll link

/// Whether the link is released and every buffer it imported has been freed.
/// Frees those given up since the last call. Never waits, touches no shared page,
/// and stays true once true. Only for the proc that owns the link.
let drained (link: Link) : bool =
    if not link.Released then false
    else
        let mutable empty = true
        for entry = 0 to link.Copies.Length - 1 do
            if not (reclaim link entry) then empty <- false
        empty
