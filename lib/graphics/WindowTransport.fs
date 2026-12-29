[<AutoOpen>]
module WindowTransport

open Presentation

let GPU_SURF_CREATE  = 12
let GPU_SURF_PRESENT = 13
let GPU_SURF_MOVE    = 14
let GPU_SURF_DESTROY = 15
let GPU_SURF_PRESENT_ZC = 21
let GPU_DEMO_REAPED = 18
let GPU_DEMO_REPORT = 19

// Graphics lanes are provisioned by the composer, not opened by handle
// lookup. The client gets one transmit ticket and only its own receive
// tickets, never the controller or the provider side of any lane.
[<Struct>]
type GpuPort = private { Send: SendEndpoint; Reply: RecvEndpoint; Events: RecvEndpoint }

let gpuNoPort : GpuPort = { Send = 0L<sendendpoint>; Reply = 0L<recvendpoint>; Events = 0L<recvendpoint> }
let gpuPortAvailable (port: GpuPort) = int64 port.Send <> 0L && int64 port.Reply <> 0L

let gpuClosePort (port: GpuPort) =
    if int64 port.Send <> 0L then endpointCloseSend port.Send |> ignore
    if int64 port.Reply <> 0L then endpointCloseRecv port.Reply |> ignore
    if int64 port.Events <> 0L then endpointCloseRecv port.Events |> ignore

let private gpuTransferPort (port: GpuPort) (identity: ProcIdentity) keepTransfer =
    if not (gpuPortAvailable port) then gpuNoPort
    else
        let moved =
            { Send = endpointMoveSend port.Send identity keepTransfer
              Reply = endpointMoveRecv port.Reply identity keepTransfer
              Events = if int64 port.Events = 0L then port.Events else endpointMoveRecv port.Events identity keepTransfer }
        if gpuPortAvailable moved && (int64 port.Events = 0L || int64 moved.Events <> 0L) then moved
        else
            gpuClosePort port
            gpuNoPort

// A composer may delegate onward; the actual client gets no transfer right.
let gpuMovePort port identity = gpuTransferPort port identity true
let gpuBindPort port identity = gpuTransferPort port identity false

let gpuBindFramebufferPort (port: GpuPort) identity =
    if int64 port.Events <> 0L then endpointCloseRecv port.Events |> ignore
    gpuBindPort { Send = port.Send; Reply = port.Reply; Events = 0L<recvendpoint> } identity

[<Struct>]
type GpuServerPort = {
    Request: RecvEndpoint
    Response: SendEndpoint
    Output: SendEndpoint
    Grant: Grant
    CanPresentCandidates: bool
    AppTitle: string
    Marking: struct (string * uint32) option
    X: int
    Y: int
}

let private gpuNoServerPort =
    { Request = 0L<recvendpoint>; Response = 0L<sendendpoint>; Output = 0L<sendendpoint>
      Grant = Grant.Window; CanPresentCandidates = false; AppTitle = ""; Marking = None; X = 0; Y = 0 }

let wireGraphics grant title x y enabled =
    if not enabled then struct (gpuNoPort, gpuNoServerPort)
    else
        // A 64-byte record also needs a length word and an empty ring slot.
        let struct (reqCtl, req, serverReq) = endpointCreate 32
        let struct (respCtl, serverResp, resp) = endpointCreate 16
        let struct (evCtl, serverEv, ev) =
            if hasEvents grant then endpointCreate 512 else struct (0L<endpointctl>, 0L<sendendpoint>, 0L<recvendpoint>)
        if int64 req = 0L || int64 resp = 0L || (hasEvents grant && int64 ev = 0L) then
            if int64 reqCtl <> 0L then endpointRevoke reqCtl |> ignore
            if int64 respCtl <> 0L then endpointRevoke respCtl |> ignore
            if int64 evCtl <> 0L then endpointRevoke evCtl |> ignore
            struct (gpuNoPort, gpuNoServerPort)
        else
            struct ({ Send = req; Reply = resp; Events = ev },
                    { Request = serverReq; Response = serverResp; Output = serverEv
                      Grant = grant; CanPresentCandidates = false; AppTitle = title; Marking = None; X = x; Y = y })

// The marking belongs to the host endpoint, never to a client surface request.
let gpuMarkLinuxPort (port: GpuServerPort) label accent =
    { port with Marking = Some (struct (label, 0xff000000u ||| accent)) }

let wireWindow title x y enabled = wireGraphics Grant.Window title x y enabled
let wireWindowFactory title x y enabled = wireGraphics Grant.WindowFactory title x y enabled

let private gpuTransferServerPort (port: GpuServerPort) identity keepTransfer =
    if int64 port.Request = 0L then port
    else
        { Request = endpointMoveRecv port.Request identity keepTransfer
          Response = endpointMoveSend port.Response identity keepTransfer
          Output = if int64 port.Output = 0L then port.Output else endpointMoveSend port.Output identity keepTransfer
          Grant = port.Grant; CanPresentCandidates = port.CanPresentCandidates; AppTitle = port.AppTitle
          Marking = port.Marking; X = port.X; Y = port.Y }

let gpuMoveServerPort (port: GpuServerPort) identity = gpuTransferServerPort port identity false
let gpuDelegateServerPort (port: GpuServerPort) identity = gpuTransferServerPort port identity true

let gpuPortTokens (port: GpuPort) : struct (int64 * int64 * int64) =
    struct (int64 port.Send, int64 port.Reply, int64 port.Events)

let gpuPortFromTokens (sendTok: int64) (replyTok: int64) (evTok: int64) : GpuPort =
    { Send = sendTok * 1L<sendendpoint>; Reply = replyTok * 1L<recvendpoint>; Events = evTok * 1L<recvendpoint> }

let gpuServerPortMoved (old: GpuServerPort) (port: GpuServerPort) =
    int64 old.Request = 0L ||
    (int64 port.Request <> 0L && int64 port.Response <> 0L &&
     (int64 old.Output = 0L || int64 port.Output <> 0L))

let gpuCloseServerPort (port: GpuServerPort) =
    if int64 port.Request <> 0L then endpointCloseRecv port.Request |> ignore
    if int64 port.Response <> 0L then endpointCloseSend port.Response |> ignore
    if int64 port.Output <> 0L then endpointCloseSend port.Output |> ignore

let gpuCloseServerPorts (ports: GpuServerPort[]) =
    for port in ports do gpuCloseServerPort port

let gpuEmptyServerPort : GpuServerPort = gpuNoServerPort
let gpuServerReq (port: GpuServerPort) = port.Request
let gpuServerResp (port: GpuServerPort) = port.Response
let gpuServerOutput (port: GpuServerPort) = port.Output

// Control RPCs and asynchronous frames share an ordered reply lane.
type GpuClient = private { mutable Port: GpuPort; Frames: GpuFrames.Queue }

let gpuClientAvailable (client: GpuClient) = gpuPortAvailable client.Port
let gpuClientEvents (client: GpuClient) = endpointRecvEvent client.Port.Events

let gpuClose (client: GpuClient) =
    GpuFrames.discard client.Frames
    gpuClosePort client.Port
    client.Port <- gpuNoPort

let private gpuFrameResult client ok =
    if not ok then gpuClose client
    ok

let gpuServiceFrames client =
    gpuClientAvailable client && gpuFrameResult client (GpuFrames.pump client.Frames)

let gpuFinishFrames (client: GpuClient) deadline =
    gpuClientAvailable client && gpuFrameResult client (GpuFrames.finish client.Frames deadline)

let gpuFramePending (client: GpuClient) = GpuFrames.pending client.Frames
let gpuFrameAccepted (client: GpuClient) = GpuFrames.accepted client.Frames
let gpuFrameReplyReady (client: GpuClient) = EndpointReadable client.Port.Reply

// Out of band: neither an event record length nor an endpoint status.
let GPU_FRAME_RELEASED = -3
let GPU_FRAME_FAILED = -4
let gpuFrameEvents (client: GpuClient) =
    // A parent retiring its subtree closes both lanes. Either can wake us
    // first; only an invalid acknowledgement is a protocol failure.
    let ack = Wrap (GpuFrames.replies client.Frames, fun reply ->
        if reply = ENDPOINT_CLOSED then
            gpuClose client
            ENDPOINT_CLOSED
        elif gpuFrameResult client (GpuFrames.complete client.Frames reply) then GPU_FRAME_RELEASED
        else GPU_FRAME_FAILED)
    Choose (ack, gpuClientEvents client)

let gpuQueueFrame (client: GpuClient) sid serial buf stride x y w h =
    buf > 0 && gpuFrameResult client (GpuFrames.submit client.Frames (GpuFrames.frame sid serial buf stride x y w h))

let gpuQueueLegacyPresent (client: GpuClient) sid buf stride =
    if gpuFramePending client then false
    else
        let m = msgAlloc 32
        if m <= 0 then false
        else
            msgWriteI32 m 0 GPU_SURF_PRESENT
            msgWriteI32 m 4 sid
            msgWriteI32 m 8 buf
            msgWriteI32 m 12 stride
            msgWriteI32 m 16 0
            gpuFrameResult client (GpuFrames.submitLegacy client.Frames m buf)

let gpuOpen (port: GpuPort) =
    let connection = { Port = port; Frames = GpuFrames.create port.Send port.Reply }
    if gpuPortAvailable port then
        if endpointTrySend port.Send 0 <> 1 || syncUntil (endpointRecvEvent port.Reply) (deadlineInMs 12000L<ms>) <> 3 then
            gpuClose connection
    connection

let private gpuEnqueue (client: GpuClient) msg buf =
    let port = client.Port
    let receiver = endpointReceiverForSend port.Send
    if receiver <= 0 then
        gpuClose client
        msgRelease msg
        false
    else
        let sent = endpointTrySendRecordBufTo port.Send receiver (msgPayloadK msg) (msgSize msg * 1<bytes>) buf
        if sent = ENDPOINT_CLOSED then gpuClose client
        msgRelease msg
        sent = 1

// Materialize only in the receiver's own message pool; an allocation miss
// discards the inline bytes without leaving the endpoint between records.
let gpuClientReadEvent (client: GpuClient) length =
    if length < 4 || length > 64 || length &&& 3 <> 0 then 0
    else
        let msg = msgAlloc length
        let target = if msg > 0 then msgPayloadK msg else kptrNull
        if endpointReadRecord client.Port.Events target (length * 1<bytes>) = 1 then msg
        else
            if msg > 0 then msgRelease msg
            0

let private gpuCallWithin budget (client: GpuClient) msg buf =
    let deadline = deadlineInMs budget
    if not (gpuFinishFrames client deadline) then
        msgRelease msg
        -1
    elif not (gpuEnqueue client msg buf) then -1
    else
        let reply = syncUntil (GpuFrames.replies client.Frames) deadline
        if reply < 0 then
            if reply = NOT_READY then putS "[GPU-C] call timeout\n"
            gpuClose client
            -1
        else reply - 2

let gpuCall client msg buf = gpuCallWithin 12000L<ms> client msg buf

// All controls share a reply lane with frame credits. Drain before sending,
// and retire the connection rather than reusing it after a late reply.
let private request client command =
    let deadline = deadlineInMs 12000L<ms>
    if not (gpuFinishFrames client deadline) then -1
    else
        let tx = client.Port.Send
        if not (WireIpc.trySend tx (endpointReceiverForSend tx) command) then -1
        else
            let reply = syncUntil (GpuFrames.replies client.Frames) deadline
            if reply >= 0 then reply - 2
            else
                gpuClose client
                -1

let private control client command = request client (Graphics.RequestCodec.encode command)

let private spec width height flags x y placement : Graphics.OpenWindow =
    { W = width; H = height; Flags = flags; X = x; Y = y; Placement = placement }

let createWindow client width height flags x y absolute =
    control client (Graphics.Open (spec width height flags x y (if absolute then -1 else 0)))

type private Factory(client: GpuClient) =
    interface GraphicsCaps.IWindowFactory with
        member _.Create(width, height, flags, x, y) =
            control client (Graphics.Create (spec width height flags x y -1))
        member _.Popup(owner, width, height, flags, x, y) =
            if owner < 0 || owner = 0x7fffffff then -1
            else control client (Graphics.Create (spec width height (flags ||| COMP_F_NO_FOCUS) x y (owner + 1)))

// This local proxy cannot upgrade the endpoint: the server checks the grant.
let windowFactory client = Factory(client) :> GraphicsCaps.IWindowFactory

let gpuDestroyWindow client sid = control client (Graphics.Destroy sid) = 1
let moveWindow client sid x y = control client (Graphics.Move (sid, x, y)) = 1
let resizeWindow client sid w h = control client (Graphics.Resize (sid, w, h)) = 1

// Operation 1 acquires (1, or 0 if denied or unsupported), 2 polls and 0
// releases (1 or 0). A poll returns 0 once capture is lost, otherwise
// 0x10000000 ||| (dx &&& 0x3fff) ||| ((dy &&& 0x3fff) <<< 14), with signed
// 14-bit deltas. Capture lapses unless polled at least once a second.
// -1 means the connection itself failed.
let gpuRelativePointer (client: GpuClient) (sid: int) (serial: int) (operation: int) : int =
    control client (Graphics.RelativePointer (sid, serial, operation))

let titleWindow client sid length readByte =
    let pack offset =
        let mutable word = 0L
        for i = offset to min (offset + 7) (length - 1) do
            word <- word ||| (int64 (readByte i &&& 255) <<< ((i - offset) * 8))
        word
    let title: Graphics.Title = { Length = length; A = pack 0; B = pack 8; C = pack 16; D = pack 24; E = pack 32 }
    control client (Graphics.SetTitle (sid, title)) = 1

let gpuSetCandidate client sid serial lease caret width height buffer =
    if buffer = 0 then control client (Graphics.DismissCandidate sid)
    else
        let frame: Graphics.CandidateFrame =
            { Sid = sid; Serial = serial; Lease = lease; Caret = caret
              Width = width; Height = height; Image = WireIpc.share buffer }
        control client (Graphics.Candidate frame)

let displayBrightness client percent = control client (Graphics.Brightness percent)
// Protocol probes need the actual rejection code, unlike app producers.
let gpuPresentFrame client sid serial buf stride grant =
    let frame = Graphics.RequestCodec.encode (Graphics.Present (GpuFrames.frame sid serial buf stride 0 0 0 0))
    if not grant then Wire.detach frame |> ignore
    request client frame

let gpuQueueDemoPresent client sid buf = gpuQueueLegacyPresent client sid buf 0

let gpuReq (client: GpuClient) op a b cc d =
    if not (gpuClientAvailable client) || (op = GPU_SURF_PRESENT && b = 0) then -1
    else
        let msg = msgAlloc 32
        if msg <= 0 then -1
        else
            msgWriteI32 msg 0 op
            msgWriteI32 msg 4 a
            msgWriteI32 msg 8 b
            msgWriteI32 msg 12 cc
            msgWriteI32 msg 16 d
            gpuCall client msg (if op = GPU_SURF_PRESENT then b else 0)

// Convenience client of one native render lane (user/render.fs). The composer
// moved the lane here, so this process is its only owner. A completion arrives
// after rendering has finished: no hardware timeline crosses a process.
module NativeRender =
    // Images a context may hold at once, including the one being rendered.
    let private maxImages = 2
    let private replyLimit = 4000L<ms>

    type Context = private { Lane: Render.Port; mutable Busy: bool; mutable Images: int }
    type Fence = private { Context: Context; Serial: int; FrameW: int; FrameH: int; mutable Pending: bool }
    type Image = private { Owner: Context; Width: int; Height: int; Gpu: bool; mutable Grant: int }

    // Dropping the last reference to a GPU image also frees its host resource.
    let private drop handle =
        let gpu = vgpuIsImage handle
        bufRelease handle
        if gpu then vgpuReapImages ()

    let private copyPrefix buf (prefix: byte[]) =
        let mutable offset = 0
        let mutable ok = true
        while ok && offset < prefix.Length do
            let count = min (prefix.Length - offset) (bufSpan buf offset)
            let dst = if count > 0 then bufAtPtr buf offset count else kptrNull
            ok <- not (kIsNull dst)
            if ok then
                kCopyArrayBytes dst prefix offset count
                offset <- offset + count
        ok

    // Queue one frozen envelope of exactly length bytes. It starts with prefix,
    // and fill must write all the rest. Returns its serial, or 0. The prefix was
    // encoded for the given serial, so it cannot be sent under any other.
    let internal submitEnvelope (lane: Render.Port) serial (prefix: byte[]) length (fill: int -> bool) : int =
        if lane.Closed || serial <> lane.Next || prefix.Length = 0 || prefix.Length > length ||
           not (Render.validEnvelopeLength length) then 0
        else
            let buf = bufAllocTry length
            if buf = 0 then 0
            else
                let commands = if copyPrefix buf prefix && fill buf then bufFreeze buf else noFrozenBuf
                if commands = noFrozenBuf then
                    bufRelease buf
                    0
                else
                    let queued = Render.submit lane commands
                    // A queued envelope has its own reference.
                    bufFrozenRelease commands
                    if queued = 0 && endpointReceiverForSend lane.Submit <= 0 then Render.close lane
                    queued

    // Collect a frame of exactly this size: struct (kind, owned buffer). The kind
    // is Render.image, Render.readback, or Render.failed without a buffer. Nobody
    // would collect a late result, so a timeout closes the lane and drops it. A
    // failed completion closes it too: the worker never gives that lane another
    // session, so every later frame would be copied only to be refused.
    let internal collectFrame (lane: Render.Port) serial width height : struct (int * int) =
        let deadline = deadlineInMs replyLimit
        let struct (firstKind, firstResult) = Render.tryWait lane serial
        let mutable kind = firstKind
        let mutable result = firstResult
        while kind = Render.pending && not (deadlinePassed deadline) do
            syncUntil (Render.ready lane) deadline |> ignore
            let struct (nextKind, nextResult) = Render.tryWait lane serial
            kind <- nextKind
            result <- nextResult
        if kind = Render.pending || kind = Render.failed then
            if kind = Render.pending then putS "[GPU-C] render timeout\n"
            Render.close lane
            struct (Render.failed, 0)
        else
            let fits =
                (kind = Render.readback && Render.readbackFits result width height) ||
                (kind = Render.image && vgpuImageFits result width height)
            if fits then struct (kind, result)
            else
                if result > 0 then drop result
                struct (Render.failed, 0)

    let connect (port: Render.Port) : Context = { Lane = port; Busy = false; Images = 0 }
    let available (context: Context) = not context.Lane.Closed
    let close (context: Context) = Render.close context.Lane

    // One outstanding submission per context. encode receives the serial and
    // returns a whole Render/1 envelope, or an empty array if it cannot.
    let submit (context: Context) width height (encode: int -> byte[]) : Fence option =
        if context.Busy || not (available context) || context.Images >= maxImages ||
           width < 1 || width > RENDER_MAX_WIDTH || height < 1 || height > RENDER_MAX_HEIGHT then None
        else
            let serial = context.Lane.Next
            let envelope = encode serial
            if submitEnvelope context.Lane serial envelope envelope.Length (fun _ -> true) <> serial then None
            else
                context.Busy <- true
                Some { Context = context; Serial = serial; FrameW = width; FrameH = height; Pending = true }

    // A fence yields its image once. Waiting on it again always fails.
    let wait (fence: Fence) : Image option =
        if not fence.Pending then None
        else
            fence.Pending <- false
            let context = fence.Context
            let struct (kind, result) = collectFrame context.Lane fence.Serial fence.FrameW fence.FrameH
            context.Busy <- false
            if kind = Render.failed then None
            else
                context.Images <- context.Images + 1
                Some { Owner = context; Width = fence.FrameW; Height = fence.FrameH
                       Gpu = (kind = Render.image); Grant = result }

    let draw context width height encode =
        match submit context width height encode with
        | Some fence -> wait fence
        | None -> None

    let internal buffer (image: Image) = image.Grant

    // True if the image stayed on the GPU: its buffer is a token, not pixels.
    let isImage (image: Image) : bool = image.Gpu

    // Publishing takes a separate reference; closing a context does not
    // invalidate an accepted frame, even several compositor hops away.
    let present client sid serial (image: Image) =
        image.Grant <> 0 && gpuQueueFrame client sid serial image.Grant (image.Width * 4) 0 0 image.Width image.Height

    // Only the first release returns the image's credit to its context.
    let release (image: Image) =
        if image.Grant <> 0 then
            let handle = image.Grant
            image.Grant <- 0
            image.Owner.Images <- image.Owner.Images - 1
            drop handle

// The size belonging to a native event header, or 0 for an unknown header.
let internal windowEventSize (header: int64) : int =
    if header = COMP_EV_CONFIGURE_HDR then COMP_EV_CONFIGURE_SIZE
    elif header = COMP_EV_CLOSE_HDR then COMP_EV_CLOSE_SIZE
    elif header = COMP_EV_FOCUS_HDR then COMP_EV_FOCUS_SIZE
    elif header = COMP_EV_KEY_HDR then COMP_EV_KEY_SIZE
    elif header = COMP_EV_POINTER_HDR then COMP_EV_POINTER_SIZE
    elif header = COMP_EV_BUTTON_HDR then COMP_EV_BUTTON_SIZE
    elif header = COMP_EV_AXIS_HDR then COMP_EV_AXIS_SIZE
    elif header = COMP_EV_FRAME_DONE_HDR then COMP_EV_FRAME_DONE_SIZE
    elif header = COMP_EV_SOURCE_HDR then COMP_EV_SOURCE_SIZE
    else 0

// The hosted presenter uses its own nonblocking queue. No ordinary client
// can select a different sender or reply lane through this operation.
let windowEvents (port: GpuPort) = port.Events
let windowReplies (port: GpuPort) = port.Reply
// Spawn serial of the parent compositor, for grants accompanying a frame.
let windowPeer (client: GpuClient) = endpointReceiverForSend client.Port.Send
let trySubmitImage (client: GpuClient) payload size buf =
    let tx = client.Port.Send
    let rc = endpointTrySendRecordBufTo tx (endpointReceiverForSend tx) payload size buf
    if rc = 1 then None
    elif rc = ENDPOINT_CLOSED then Some (Always ENDPOINT_CLOSED)
    else Some (EndpointWritable(tx, 31))
