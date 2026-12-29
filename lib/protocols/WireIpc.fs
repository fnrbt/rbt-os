module WireIpc

let share (h: int) : Wire.SharedBuffer = Wire.wrapBuffer h
let handle (b: Wire.SharedBuffer) = Wire.handle b

let pair<'T> (tx: SendEndpoint) (rx: RecvEndpoint) : Wire.Channel<'T> =
    Wire.wrapChannel<'T> (int64 tx) (int64 rx)

let endpoints (channel: Wire.Channel<'T>) =
    let struct (tx, rx) = Wire.tickets channel
    struct (tx * 1L<sendendpoint>, rx * 1L<recvendpoint>)

let private close tx rx =
    endpointCloseSend tx |> ignore
    endpointCloseRecv rx |> ignore

let discard (frame: Wire.Frame) =
    match Wire.detach frame with
    | Wire.Empty -> ()
    | Wire.Shared b -> bufRelease (handle b)
    | Wire.Moved (tx, rx) -> close (tx * 1L<sendendpoint>) (rx * 1L<recvendpoint>)

// Positive IDs are operations; replies use the negated operation ID.
let private validId id = id <> 0 && id <> -2147483648

// Adapters that multiplex records already own a bounded receive scratch area.
// The optional reference comes only from endpointReadRecordBuf.
let internal readFrame p words =
    let frame = Wire.create (kRd64 p 0<bytes>) (kRd32 p 8<bytes>) words
    for i = 0 to words - 1 do
        Wire.put frame i (kRd32 p (12<bytes> + i * 4<bytes>))
    frame

let internal writeFrame p frame =
    kWr64 p 0<bytes> (Wire.abi frame)
    kWr32 p 8<bytes> (Wire.id frame)
    for i = 0 to Wire.count frame - 1 do
        kWr32 p (12<bytes> + i * 4<bytes>) (Wire.word frame i)
    12<bytes> + Wire.count frame * 4<bytes>

let trySend (tx: SendEndpoint) (receiver: int) (frame: Wire.Frame) =
    let words = Wire.count frame
    let trailer = if Wire.kind frame = 2 then 8 else 0
    let length = 12 + words * 4 + trailer
    if receiver <= 0 || length > 64 || not (validId (Wire.id frame)) then false
    else
        let msg = msgAllocScoped length
        if msg = 0 then false
        else
            let p = msgPayloadK msg
            writeFrame p frame |> ignore
            let size = length * 1<bytes>
            let sent =
                match Wire.attachment frame with
                | Wire.Empty -> endpointTrySendRecordTo tx receiver p size = 1
                | Wire.Shared b -> endpointTrySendRecordBufTo tx receiver p size (handle b) = 1
                | Wire.Moved (send, receive) ->
                    endpointIntroduceRecordTo tx receiver p size (send * 1L<sendendpoint>) (receive * 1L<recvendpoint>)
            msgRelease msg
            sent

// The event already consumed the length. If the body cannot be allocated,
// consume it into a null destination and release any associated authority.
// A malformed boundary, unlike an allocation miss, poisons the lane.
let private receiveFrom (rx: RecvEndpoint) sender (length: int) =
    if length < 12 || length > 64 || length &&& 3 <> 0 then
        endpointCloseRecv rx |> ignore
        None
    else
        let msg = msgAllocScoped length
        let p = if msg = 0 then kptrNull else msgPayloadK msg
        let struct (status, grant, tx, input) = endpointReadAttachedRecordFrom rx sender p (length * 1<bytes>)
        let moved = tx <> 0L<sendendpoint>
        let result =
            if status <> 1 || msg = 0 || not (validId (kRd32 p 8<bytes>)) then
                if grant <> 0 then bufRelease grant
                if moved then close tx input
                if status <> 1 then endpointCloseRecv rx |> ignore
                None
            else
                let words = length / 4 - 3 - (if moved then 2 else 0)
                let frame = readFrame p words
                if grant <> 0 then Wire.attachBuffer frame (share grant)
                elif moved then Wire.attachChannel frame (pair<unit> tx input)
                Some frame
        if msg <> 0 then msgRelease msg
        result

let receive (rx: RecvEndpoint) (length: int) =
    receiveFrom rx (endpointSenderForRecv rx) length

// Endpoints are process-local. Pin both lanes to the original spawn serial;
// there is no request nonce, so a timeout must retire the entire connection.
let transport (tx: SendEndpoint) (rx: RecvEndpoint) (timeoutMs: int) : Wire.Transport =
    let peer = endpointReceiverForSend tx
    let mutable busy = false
    let send frame =
        not busy && peer > 0 && endpointSenderForRecv rx = peer && trySend tx peer frame
    let request frame =
        if not (send frame) then None
        else
            busy <- true
            let deadline = if timeoutMs > 0 then deadlineInMs (int64 timeoutMs * 1L<ms>) else deadlineNever
            let length = syncUntil (endpointRecvEvent rx) deadline
            let result = if length < 0 then None else receiveFrom rx peer length
            match result with
            | None -> close tx rx
            | Some _ -> busy <- false
            result
    { Send = send; Request = request; Discard = discard }
