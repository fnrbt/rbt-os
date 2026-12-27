module GpuFrames

// The endpoint can carry exactly one mutable grant. Keep at most one more
// snapshot per surface locally, in FIFO order across a rootless client's
// windows. A staged reference belongs to this queue until sent or replaced.
let maxSurfaces = 4

type Queue = private {
    Send: SendEndpoint
    Reply: Event
    mutable Active: bool
    mutable Count: int
    mutable Staged: int[]
}

let create send reply =
    { Send = send; Reply = endpointRecvEvent reply; Active = false; Count = 0; Staged = [||] }

let pending q = q.Active
let replies q = q.Reply

let private drop m =
    let frame = kStruct<CompSurfPresent> (msgPayloadK m)
    bufRelease (int frame.Buf)
    msgRelease m

let discard q =
    for i = 0 to q.Count - 1 do drop q.Staged.[i]
    q.Count <- 0
    q.Active <- false

let private send q m buf =
    let receiver = endpointReceiverForSend q.Send
    receiver > 0 && endpointTrySendRecordBufTo q.Send receiver (msgPayloadK m) (msgSize m * 1<bytes>) buf = 1

// A successful unfenced present replies only after dropping the old front.
// A superseded serial (4) also releases the grant; CONFIGURE drives repaint.
// The next grant can now be published, even if the app has no more input.
let complete q reply =
    if not q.Active || (reply <> 3 && reply <> 4) then false
    elif q.Count = 0 then
        q.Active <- false
        true
    else
        let m = q.Staged.[0]
        let frame = kStruct<CompSurfPresent> (msgPayloadK m)
        let sent = send q m (int frame.Buf)
        if sent then
            drop m
            q.Count <- q.Count - 1
            for i = 0 to q.Count - 1 do q.Staged.[i] <- q.Staged.[i + 1]
        sent

// Controls share the reply lane, so finish all earlier submissions before
// issuing a control RPC. Normal presentation never enters this barrier.
let finish q deadline =
    let mutable ok = true
    while ok && q.Active do
        ok <- complete q (syncUntil q.Reply deadline)
    ok

let pump q =
    let mutable ok = true
    let mutable ready = q.Active
    while ready && ok do
        let reply = trySync q.Reply
        if reply = NOT_READY then ready <- false
        else
            ok <- complete q reply
            ready <- q.Active
    ok

// Takes the message, not the caller's reference. Legacy full-frame producers
// only submit on an idle lane. Typed producers may replace a staged snapshot.
let submit q m buf =
    if not (pump q) then
        msgRelease m
        false
    elif not q.Active then
        q.Active <- send q m buf
        msgRelease m
        q.Active
    else
        let mutable frame = kStruct<CompSurfPresent> (msgPayloadK m)
        let mutable i = 0
        while i < q.Count && (kStruct<CompSurfPresent> (msgPayloadK q.Staged.[i])).Sid <> frame.Sid do
            i <- i + 1
        if i = maxSurfaces then
            msgRelease m
            false
        else
            if q.Staged.Length = 0 then q.Staged <- Array.zeroCreate maxSurfaces
            bufRetain buf
            if i < q.Count then
                // Damage was relative to the skipped frame. Both grants are
                // complete snapshots, so full damage remains correct across
                // partial updates, even if the configured size also changed.
                frame.Dx <- 0
                frame.Dy <- 0
                frame.Dw <- 0
                frame.Dh <- 0
                drop q.Staged.[i]
            else q.Count <- q.Count + 1
            q.Staged.[i] <- m
            true

let message sid serial buf stride x y w h =
    // A staged record can outlive a scheduling turn. Process retirement
    // must reclaim it even if the client never gets to close its lane.
    let m = msgAllocScoped COMP_SURF_PRESENT_SIZE
    if m > 0 then
        let mutable frame = kStruct<CompSurfPresent> (compMsgInit (msgPayloadK m) COMP_SURF_PRESENT_HDR)
        frame.Sid <- sid
        frame.Stride <- stride
        frame.Buf <- int64 buf
        frame.Fence <- 0L
        frame.Fmt <- COMP_FMT_XRGB8888
        frame.Serial <- serial
        frame.Dx <- x
        frame.Dy <- y
        frame.Dw <- w
        frame.Dh <- h
    m
