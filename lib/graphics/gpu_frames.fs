module GpuFrames

// One active grant, plus the latest complete snapshot per factory window.
// Staging consumes a local reference, not a second endpoint credit.
type Queue = private {
    Send: SendEndpoint
    Reply: Event
    mutable Active: bool
    mutable Accepted: bool
    mutable Count: int
    mutable Staged: Graphics.Frame[]
}

let create send reply =
    { Send = send; Reply = endpointRecvEvent reply; Active = false; Accepted = false; Count = 0; Staged = [||] }

let pending q = q.Active
let accepted q = q.Accepted
let replies q = q.Reply
let private drop (frame: Graphics.Frame) =
    let handle = WireIpc.handle frame.Image
    // A staged GPU image may outlive its producer's own reference.
    let image = vgpuIsImage handle
    bufRelease handle
    if image then vgpuReapImages ()

let discard q =
    for i = 0 to q.Count - 1 do drop q.Staged.[i]
    q.Count <- 0
    q.Active <- false

let private send q frame =
    WireIpc.trySend q.Send (endpointReceiverForSend q.Send) (Graphics.RequestCodec.encode (Graphics.Present frame))

// A successful unfenced present replies only after dropping the old front.
// A superseded serial (4) also releases the grant; CONFIGURE drives repaint.
let complete q reply =
    if not q.Active || (reply <> 3 && reply <> 4) then false
    elif q.Count = 0 then
        q.Accepted <- reply = 3
        q.Active <- false
        true
    else
        q.Accepted <- reply = 3
        let frame = q.Staged.[0]
        let sent = send q frame
        if sent then
            drop frame
            q.Count <- q.Count - 1
            for i = 0 to q.Count - 1 do q.Staged.[i] <- q.Staged.[i + 1]
        sent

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

let submit q (frame: Graphics.Frame) =
    if not (pump q) then false
    elif not q.Active then
        q.Active <- send q frame
        q.Active
    else
        let mutable i = 0
        while i < q.Count && q.Staged.[i].Sid <> frame.Sid do i <- i + 1
        if i = Presentation.factoryCapacity then false
        else
            if q.Staged.Length = 0 then q.Staged <- Array.zeroCreate Presentation.factoryCapacity
            bufRetain (WireIpc.handle frame.Image)
            if i < q.Count then
                // The skipped snapshot may have damaged any part of this frame.
                drop q.Staged.[i]
                q.Staged.[i] <- { frame with Dx = 0; Dy = 0; Dw = 0; Dh = 0 }
            else
                q.Staged.[i] <- frame
                q.Count <- q.Count + 1
            true

let submitLegacy q m buf =
    let receiver = endpointReceiverForSend q.Send
    q.Active <- receiver > 0 && endpointTrySendRecordBufTo q.Send receiver (msgPayloadK m) (msgSize m * 1<bytes>) buf = 1
    msgRelease m
    q.Active

let frame sid serial buf stride x y w h : Graphics.Frame =
    { Sid = sid; Serial = serial; Stride = stride; Dx = x; Dy = y; Dw = w; Dh = h; Image = WireIpc.share buf }

// The endpoint has already consumed and bounded the complete record. The
// caller retains responsibility for dropping a rejected imported reference.
let decode p length grant =
    if length < 12 || length > 64 || length % 4 <> 0 || kRd64 p 0<bytes> <> Graphics.RequestCodec.abi then None
    else
        let frame = WireIpc.readFrame p (length / 4 - 3)
        if grant <> 0 then Wire.attachBuffer frame (WireIpc.share grant)
        Graphics.RequestCodec.tryDecode frame
