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

// One record, in 32-bit words: header, position, three 64-bit endpoint tickets,
// then the UTF-8 mark padded with zeros. A whole number of three-word groups
// lets the receiver recover the tickets even with no message to read into.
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

// Everything that can fail without moving a right is checked first.
let private deliver (tx: SendEndpoint) (title: string) (x: int) (y: int) factory : Result<GpuPort, string> =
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
            let marked = strCopyBytes title (kAdd p (markOffset * 1<bytes>)) (markMax * 1<bytes>)
            if marked <= 0<bytes> then
                msgRelease m
                Error "a machine window needs a title"
            else
                let struct (client, server) =
                    if factory then wireWindowFactory title x y true
                    else wireWindow title x y true
                if not (gpuPortAvailable client) then
                    msgRelease m
                    Error "no window endpoints are available"
                else
                    let request = requestControl client
                    let moved = gpuMoveServerPort server desktop
                    let sent =
                        if not (gpuServerPortMoved server moved) then 0
                        else
                            kWr32 p 0<bytes> (if factory then headerFactory else headerWindow)
                            kWr32 p 4<bytes> (x ||| (y <<< 16))
                            kWr64 p 8<bytes> (int64 (gpuServerReq moved))
                            kWr64 p 16<bytes> (int64 (gpuServerResp moved))
                            kWr64 p 24<bytes> (int64 (gpuServerOutput moved))
                            endpointTrySendRecordTo tx receiver p (recordSize * 1<bytes>)
                    msgRelease m
                    if sent = 1 then Ok client
                    else
                        abandon client request
                        Error "the desktop did not accept the window"

/// Open one window with its content at x, y on the desktop. launch receives the
/// client port and owns it on success. On Error the port is closed, and the
/// desktop retires the window by itself.
let openWindowAt (tx: SendEndpoint) (title: string) (x: int) (y: int) (width: int) (height: int)
                 (launch: GpuPort -> Result<string, string>) : Result<string, string> =
    if width <= 0 || height <= 0 then Error "invalid window size"
    elif x < 0 || x > originMax || y < 0 || y > originMax then Error "invalid window position"
    else
        match deliver tx title x y false with
        | Error e -> Error e
        | Ok client ->
            match launch client with
            | Ok value -> Ok value
            | Error e ->
                // Harmless if launch already moved or closed the port.
                gpuClosePort client
                Error e

/// openWindowAt the default position.
let openWindow (tx: SendEndpoint) (title: string) (width: int) (height: int)
               (launch: GpuPort -> Result<string, string>) : Result<string, string> =
    openWindowAt tx title originX originY width height launch

/// Open a window factory for a client which creates its own windows. launch
/// receives the default width and height, then the client port. Ok is title.
let openFactory (tx: SendEndpoint) (title: string)
                (launch: int -> int -> GpuPort -> AppRunner.ArResult<ProcIdentity>) : Result<string, string> =
    match deliver tx title originX originY true with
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

let private serverPort (x: int) (y: int) (requestTok: int64) (responseTok: int64) (outputTok: int64) : GpuServerPort =
    { gpuEmptyServerPort with
        Request = requestTok * 1L<recvendpoint>
        Response = responseTok * 1L<sendendpoint>
        Output = outputTok * 1L<sendendpoint>
        X = x
        Y = y }

let private token (low: int) (high: int) : int64 =
    (int64 high <<< 32) ||| (int64 low &&& 0xFFFFFFFFL)

// With no message to read into, take the record in groups of three words and
// close its window, so that the client sees a closed port and not a timeout.
let private refuse (rx: RecvEndpoint) =
    let struct (s0, _, _, a) = endpointTryRead3 rx
    let struct (s1, b, c, d) = endpointTryRead3 rx
    let struct (s2, e, f, _) = endpointTryRead3 rx
    endpointTryRead3 rx |> ignore
    endpointTryRead3 rx |> ignore
    if s0 = 1 && s1 = 1 && s2 = 1 then
        gpuCloseServerPort (serverPort originX originY (token a b) (token c d) (token e f))
    putS "[MACHINES] no memory to attach a window\n"

let private decode (p: KPtr) : GpuServerPort option =
    let header = kRd32 p 0<bytes>
    let position = kRd32 p 4<bytes>
    let x = position &&& 0xFFFF
    let y = (position >>> 16) &&& 0xFFFF
    let port = serverPort x y (kRd64 p 8<bytes>) (kRd64 p 16<bytes>) (kRd64 p 24<bytes>)
    let mutable length = 0
    while length < markMax && kRd8 p ((markOffset + length) * 1<bytes>) <> 0 do
        length <- length + 1
    let complete = int64 port.Request <> 0L && int64 port.Response <> 0L && int64 port.Output <> 0L
    if (header <> headerWindow && header <> headerFactory) || x > originMax || y > originMax ||
       length = 0 || not complete then
        gpuCloseServerPort port
        putS "[MACHINES] invalid window request\n"
        None
    else
        let mark = strFromBytes (kAdd p (markOffset * 1<bytes>)) (length * 1<bytes>)
        // The grant is one of two window kinds. This lane cannot ask for a
        // display, a render context or candidate presentation.
        Some { port with
                Grant = (if header = headerFactory then Presentation.Grant.WindowFactory else Presentation.Grant.Window)
                CanPresentCandidates = false
                AppTitle = mark
                Marking = Some (struct (mark, hostAccent)) }

/// Handler for HostedOverlay.Wakes, paired with endpointRecvEvent rx: n is the
/// record length which that event consumed, or a negative endpoint status.
let receive (rx: RecvEndpoint) (n: int) : GpuServerPort option =
    if n < 0 then None
    elif n <> recordSize then
        // The next record boundary is unknown, so the lane cannot be reused.
        endpointCloseRecv rx |> ignore
        putS "[MACHINES] window lane closed: invalid record length\n"
        None
    else
        let m = msgAlloc recordSize
        if m <= 0 then
            refuse rx
            None
        else
            let p = msgPayloadK m
            let port =
                if endpointReadRecord rx p (recordSize * 1<bytes>) = 1 then decode p
                else None
            msgRelease m
            port
