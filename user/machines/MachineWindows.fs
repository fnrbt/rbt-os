module MachineWindows

// A directed lane from the trusted profiles provider to the root desktop.
// The provider wires a window, hands its server half to the compositor, then
// launches the client. Nothing here waits: the desktop may itself be blocked
// on an activation reply from the provider, and it attaches the window when
// it next runs. The caller creates the lane and moves each end to its owner.

open Units
open Base
open Ipc
open Proc

// One record per window: header, position, three 64-bit endpoint tickets, then the
// UTF-8 mark padded with zeros.
[<Literal>]
let private recordSize = 60
[<Literal>]
let private recordWords = 16 // including the length word
[<Literal>]
let private markOffset = 32
[<Literal>]
let private markMax = 28
[<Literal>]
let private headerWindow = 0x4D570100
[<Literal>]
let private headerFactory = 0x4D570101
/// The window of a nested desktop without a Render/1 lane, laid out as a plain window.
[<Literal>]
let private headerDesktop = 0x4D570103
/// A nested desktop's window with its Render/1 lane, in one record of the same size. The lane's
/// request and reply tickets take the place of the mark, then come the mark's length
/// and two zero words. The mark itself, a whole padded field, is in the one buffer
/// attached to the record. IPC attaches a buffer only while the lane is empty.
[<Literal>]
let private headerMachineRender = 0x4D570102
[<Literal>]
let private renderRequestsOffset = 32
[<Literal>]
let private renderRepliesOffset = 40
[<Literal>]
let private markLengthOffset = 48
// The receiver's scratch: the longest record which IPC frames, then a private copy
// of an attached mark.
[<Literal>]
let private bodyMax = 64
[<Literal>]
let private scratchSize = 96
// A 64-byte record also needs a length word and an empty ring slot.
[<Literal>]
let private renderRingWords = 32
[<Literal>]
let private defaultWidth = 960
[<Literal>]
let private defaultHeight = 640
[<Literal>]
let private originX = 96
[<Literal>]
let private originY = 64
// Each coordinate takes half of the position word, whose sign bit stays clear.
[<Literal>]
let private originMax = 32767

let private hostAccent = 0xff2e9e6bu

// Before delivery the desktop knows nothing about the server half, so nobody
// there can free the request ring. Its creator revokes it; closing the client's
// receive ends frees the other two.
let private abandon (client: GpuPort) (request: EndpointCtl) =
    endpointRevoke request |> ignore
    gpuClosePort client

/// The revocation right over a window's request lane, or 0. Only the proc which
/// opened the window can use it, and must take it before it moves the port.
/// Revoking makes the desktop retire the window, wherever its client runs.
let requestControl (client: GpuPort) : EndpointCtl =
    let struct (sendTok, _, _) = gpuPortTokens client
    endpointSendChannel (sendTok * 1L<sendendpoint>) * 1L<endpointctl>

/// Both halves of a fresh render lane, before the server half moves.
type private RenderLane =
    { Client: Launch.Port
      Requests: RecvEndpoint
      Replies: SendEndpoint }

// The creator keeps the controls. Withdraw revokes both rings with everything in
// them, wherever their halves are, and may be repeated.
let private mintRender () : RenderLane option =
    let struct (requestCtl, requestTx, requestRx) = endpointCreate renderRingWords
    let struct (replyCtl, replyTx, replyRx) = endpointCreate renderRingWords
    let revoke () =
        endpointRevoke requestCtl |> ignore
        endpointRevoke replyCtl |> ignore
    if int64 requestCtl = 0L || int64 replyCtl = 0L then
        revoke ()
        None
    else
        let grant: Launch.Port =
            { Role = RenderGuest.role; Channel = WireIpc.pair<unit> requestTx replyRx; Withdraw = revoke }
        Some { Client = grant; Requests = requestRx; Replies = replyTx }

// Bytes of a mark field before its first zero.
let private markLength (field: KPtr) : int =
    let mutable length = 0
    while length < markMax && kRd8 field (length * 1<bytes>) <> 0 do
        length <- length + 1
    length

// Write the mark into a zeroed record. A plain window's is inline, cut to fit. A
// render window's is never cut: the caller owns the buffer returned for it.
let private writeMark (record: KPtr) (title: string) (render: bool) : Result<int, string> =
    let size = int (strByteLen title)
    if size <= 0 then Error "a machine window needs a title"
    elif not render then
        if strCopyBytes title (kAdd record (markOffset * 1<bytes>)) (markMax * 1<bytes>) > 0<bytes> then Ok 0
        else Error "a machine window needs a title"
    elif size > markMax then Error "the machine window's title is too long"
    else
        let grant = bufAlloc markMax
        let capacity = if grant <> 0 then bufCap grant else 0
        let field = if capacity >= markMax then bufAtPtr grant 0 capacity else kptrNull
        if kIsNull field then
            if grant <> 0 then bufRelease grant
            Error "no memory for the window's mark"
        else
            // The receiver can see the whole page, so leave nothing old in it.
            kZero field (capacity * 1<bytes>)
            let written = int (strCopyBytes title field (markMax * 1<bytes>))
            if written <> size || markLength field <> size then
                bufRelease grant
                Error "the machine window's title is not valid"
            else
                kWr32 record (markLengthOffset * 1<bytes>) size
                Ok grant

// Everything that can fail without moving a right is checked first. The caller
// withdraws the render lane on Error. authority is Window, Desktop or WindowFactory,
// and only a Desktop may come with a render lane.
let private deliver (tx: SendEndpoint) (title: string) (x: int) (y: int) (authority: Presentation.Grant)
                    (render: RenderLane option) : Result<GpuPort, string> =
    let receiver = endpointReceiverForSend tx
    let desktop = if receiver > 0 then procIdentityForSerial receiver else 0L<procidentity>
    if int64 desktop = 0L then Error "the desktop is unavailable"
    elif endpointSendRoom tx < recordWords then Error "the desktop has too many windows waiting"
    else
        let m = msgAlloc recordSize
        if m <= 0 then Error "no memory for the window request"
        else
            let p = msgPayloadK m
            kZero p (recordSize * 1<bytes>)
            match writeMark p title render.IsSome with
            | Error e ->
                msgRelease m
                Error e
            | Ok grant ->
                // A queued record holds its own reference to the buffer.
                let drop () =
                    msgRelease m
                    if grant <> 0 then bufRelease grant
                let struct (client, window) = wireGraphics authority title x y true
                if not (gpuPortAvailable client) then
                    drop ()
                    Error "no window endpoints are available"
                else
                    let request = requestControl client
                    let server: GpuServerPort =
                        match render with
                        | Some lane -> { window with RenderRequests = lane.Requests; RenderReplies = lane.Replies }
                        | None -> window
                    let moved = gpuMoveServerPort server desktop
                    let sent =
                        if not (gpuServerPortMoved server moved) then ENDPOINT_CLOSED
                        else
                            let header =
                                if render.IsSome then headerMachineRender
                                elif authority = Presentation.Grant.Desktop then headerDesktop
                                elif authority = Presentation.Grant.WindowFactory then headerFactory
                                else headerWindow
                            kWr32 p 0<bytes> header
                            kWr32 p 4<bytes> (x ||| (y <<< 16))
                            kWr64 p 8<bytes> (int64 (gpuServerReq moved))
                            kWr64 p 16<bytes> (int64 (gpuServerResp moved))
                            kWr64 p 24<bytes> (int64 (gpuServerOutput moved))
                            if render.IsSome then
                                kWr64 p (renderRequestsOffset * 1<bytes>) (int64 moved.RenderRequests)
                                kWr64 p (renderRepliesOffset * 1<bytes>) (int64 moved.RenderReplies)
                            // Without a buffer this is a plain record.
                            endpointTrySendRecordBufTo tx receiver p (recordSize * 1<bytes>) grant
                    drop ()
                    if sent = 1 then Ok client
                    else
                        abandon client request
                        // 0: a render window needs an empty lane, and this one is not.
                        if sent = 0 then Error "the desktop is still opening another window; try again"
                        else Error "the desktop did not accept the window"

// Both kinds of single window. Only openMachineAt may ask for a Desktop or a render lane.
let private openAt (authority: Presentation.Grant) (tx: SendEndpoint) (title: string) (x: int) (y: int)
                   (width: int) (height: int) (render: bool)
                   (launch: GpuPort -> Launch.Port option -> Result<string, string>) : Result<string, string> =
    if width <= 0 || height <= 0 then Error "invalid window size"
    elif x < 0 || x > originMax || y < 0 || y > originMax then Error "invalid window position"
    else
        let lane = if render then mintRender () else None
        if render && lane.IsNone then Error "no render endpoints are available for this machine"
        else
            let grant = Option.map (fun (l: RenderLane) -> l.Client) lane
            let withdraw () = Option.iter (fun (port: Launch.Port) -> port.Withdraw ()) grant
            match deliver tx title x y authority lane with
            | Error e ->
                withdraw ()
                Error e
            | Ok client ->
                match launch client grant with
                | Ok value -> Ok value
                | Error e ->
                    // Harmless if launch already moved or closed the ports.
                    withdraw ()
                    gpuClosePort client
                    Error e

/// Open the window of a nested desktop, with its content at x, y. The window has
/// Grant.Desktop with or without rendering, so launch must give its port only to a
/// signed desktop's compositor. An ordinary application uses openWindowAt.
///
/// render says that the caller has authorized this machine for Render/1: launch then
/// also receives a port for RenderGuest.role, whose server half goes to the desktop in
/// the window's own record. If that is not possible the whole open fails, without
/// calling launch. launch receives None only if render is false, and must then start
/// the machine without the role. The desktop's render factory is never sent here.
///
/// launch owns both ports on success. On Error both are closed, and the desktop
/// retires the window by itself.
let openMachineAt (tx: SendEndpoint) (title: string) (x: int) (y: int) (width: int) (height: int) (render: bool)
                  (launch: GpuPort -> Launch.Port option -> Result<string, string>) : Result<string, string> =
    openAt Presentation.Grant.Desktop tx title x y width height render launch

/// Open one ordinary window with its content at x, y on the desktop, without rendering.
/// launch receives the client port and owns it on success. On Error the port is
/// closed, and the desktop retires the window by itself.
let openWindowAt (tx: SendEndpoint) (title: string) (x: int) (y: int) (width: int) (height: int)
                 (launch: GpuPort -> Result<string, string>) : Result<string, string> =
    openAt Presentation.Grant.Window tx title x y width height false (fun client _ -> launch client)

/// openWindowAt the default position.
let openWindow (tx: SendEndpoint) (title: string) (width: int) (height: int)
               (launch: GpuPort -> Result<string, string>) : Result<string, string> =
    openWindowAt tx title originX originY width height launch

/// Open a window factory for a client which creates its own windows. launch
/// receives the default width and height, then the client port. Ok is title.
let openFactory (tx: SendEndpoint) (title: string)
                (launch: int -> int -> GpuPort -> AppRunner.ArResult<ProcIdentity>) : Result<string, string> =
    match deliver tx title originX originY Presentation.Grant.WindowFactory None with
    | Error e -> Error e
    | Ok client ->
        match launch defaultWidth defaultHeight client with
        | AppRunner.Ok child when int64 child <> 0L -> Ok title
        | AppRunner.Ok _ ->
            gpuClosePort client
            Error "the application did not start"
        | AppRunner.Err e ->
            gpuClosePort client
            Error e

/// The desktop's end of the lane. Its scratch is allocated once, before any record is
/// read, so a later lack of memory cannot lose the tickets in one.
type Receiver = private {
    Rx: RecvEndpoint
    Scratch: int
    Body: KPtr }

/// Call in the process which owns rx, before it serves the lane. Without memory this
/// closes the lane unread and returns None: providers then see that the desktop is
/// unavailable.
let openReceiver (rx: RecvEndpoint) : Receiver option =
    // Scoped, so that it is also freed if this process is killed.
    let scratch = msgAllocScoped scratchSize
    let body = if scratch > 0 then msgPayloadK scratch else kptrNull
    if kIsNull body then
        if scratch > 0 then msgRelease scratch
        endpointCloseRecv rx |> ignore
        putS "[MACHINES] window lane closed: no memory to receive windows\n"
        None
    else Some { Rx = rx; Scratch = scratch; Body = body }

/// Close the lane and free the scratch. The receiver cannot be used afterwards.
let closeReceiver (receiver: Receiver) : unit =
    endpointCloseRecv receiver.Rx |> ignore
    msgRelease receiver.Scratch

// The headers whose records carry the mark inline, and no render tickets.
let private isPlain (header: int) : bool =
    header = headerWindow || header = headerFactory || header = headerDesktop

// The rights named by the record in scratch. Only the plain headers have a mark
// where the render tickets would be. A ticket works only if it was moved here.
let private delivered (p: KPtr) : GpuServerPort =
    let header = kRd32 p 0<bytes>
    let position = kRd32 p 4<bytes>
    let plain = isPlain header
    let renderRequests = if plain then 0L else kRd64 p (renderRequestsOffset * 1<bytes>)
    let renderReplies = if plain then 0L else kRd64 p (renderRepliesOffset * 1<bytes>)
    { gpuEmptyServerPort with
        Request = kRd64 p 8<bytes> * 1L<recvendpoint>
        Response = kRd64 p 16<bytes> * 1L<sendendpoint>
        Output = kRd64 p 24<bytes> * 1L<sendendpoint>
        RenderRequests = renderRequests * 1L<recvendpoint>
        RenderReplies = renderReplies * 1L<sendendpoint>
        X = position &&& 0xFFFF
        Y = (position >>> 16) &&& 0xFFFF }

// Copy an attached mark field into scratch, so that the buffer can go at once.
let private copyMark (grant: int) (field: KPtr) : bool =
    let source = if bufLen grant = markMax then bufAtPtr grant 0 markMax else kptrNull
    if kIsNull source then false
    else
        kCopy field source (markMax * 1<bytes>)
        true

// The record must give the mark's exact length, and all the padding must be zero.
let private renderMarkValid (p: KPtr) (field: KPtr) (length: int) : bool =
    let mutable valid =
        length > 0 && kRd32 p (markLengthOffset * 1<bytes>) = length &&
        kRd32 p 52<bytes> = 0 && kRd32 p 56<bytes> = 0
    for i = length to markMax - 1 do
        if kRd8 field (i * 1<bytes>) <> 0 then valid <- false
    valid

// Closes nothing: the caller closes the rights in a record which this refuses.
let private decode (p: KPtr) (attached: bool) (copied: bool) : GpuServerPort option =
    let header = kRd32 p 0<bytes>
    let machine = header = headerMachineRender
    let port = delivered p
    let field = kAdd p ((if machine then bodyMax else markOffset) * 1<bytes>)
    let length = markLength field
    let complete = int64 port.Request <> 0L && int64 port.Response <> 0L && int64 port.Output <> 0L
    let layoutOk =
        if machine then
            copied && int64 port.RenderRequests <> 0L && int64 port.RenderReplies <> 0L && renderMarkValid p field length
        else isPlain header && not attached && length > 0
    if not layoutOk || not complete || port.X > originMax || port.Y > originMax then None
    else
        let mark = strFromBytes field (length * 1<bytes>)
        // The header alone selects one of three window kinds. This lane cannot ask
        // for a display or candidate presentation, and carries at most the server
        // ends of one machine's render lane, never a factory for more.
        let authority =
            if machine || header = headerDesktop then Presentation.Grant.Desktop
            elif header = headerFactory then Presentation.Grant.WindowFactory
            else Presentation.Grant.Window
        Some { port with
                Grant = authority
                CanPresentCandidates = false
                AppTitle = mark
                Marking = Some (struct (mark, hostAccent)) }

/// Handler for HostedOverlay.Wakes, paired with endpointRecvEvent on the same lane: n
/// is the record length which that event consumed, or a negative endpoint status. Each
/// record stands alone: it becomes one window, or every right in it is closed.
let receive (receiver: Receiver) (n: int) : GpuServerPort option =
    let closeLane (reason: string) =
        endpointCloseRecv receiver.Rx |> ignore
        putS "[MACHINES] window lane closed: "; putS reason; nl ()
    if n < 0 then None
    elif n = 0 || n > bodyMax || n &&& 3 <> 0 then
        // The next record boundary is unknown.
        closeLane "invalid record length"
        None
    else
        let p = receiver.Body
        kZero p (scratchSize * 1<bytes>)
        let struct (status, grant) = endpointReadRecordBuf receiver.Rx p (n * 1<bytes>)
        let copied = grant <> 0 && copyMark grant (kAdd p (bodyMax * 1<bytes>))
        if grant <> 0 then bufRelease grant
        let port = if status = 1 && n = recordSize then decode p (grant <> 0) copied else None
        if port.IsNone then
            // Status 0 can still leave a whole body here, when only its buffer was
            // lost. The scratch was zero, so a body which was not read closes nothing.
            gpuCloseServerPort (delivered p)
            putS "[MACHINES] invalid window request\n"
            if status <> 1 && kRd32 p 0<bytes> = 0 then closeLane "no record body"
        // No ticket or mark stays between records.
        kZero p (scratchSize * 1<bytes>)
        port
