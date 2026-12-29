[<AutoOpen>]
module FwClient

open Firmware

let FW_EIO = -5
let FW_EACCES = -13
let FW_ENOENT = -2           // no such file on any firmware volume
let FW_ENOMEM = -12
let FW_ENOESP = -19          // no readable FAT32 volume with a firmware/ dir
let FW_EINVAL = -22
let FW_ETOOBIG = -27
let FW_ETIMEDOUT = -110
let FW_ENOTCONN = -107

let FW_NAME_MAX = 128<bytes>
// AC 8260/8265 signed split firmware and bare-metal TrueType font pack.
let FW_MAX_BYTES = 8388608<bytes>
let FW_MAX_DEPTH = 8
let FW_COMP_MAX = 100

[<Struct>]
type FwPort = private { Request: SendEndpoint; Reply: RecvEndpoint }

[<Struct>]
type FwServicePort = private { Requests: RecvEndpoint; Replies: SendEndpoint }

let fwNoPort : FwPort = { Request = 0L<sendendpoint>; Reply = 0L<recvendpoint> }
let fwPortValid (port: FwPort) = port.Request <> 0L<sendendpoint>

// Exactly one in-flight request and one response per connection. No message
// contains a return address; the two directions are wired as a unit.
let fwLink () =
    let struct (qctl, send, recv) = endpointCreate 8
    let struct (rctl, reply, receive) = endpointCreate 8
    if qctl = 0L<endpointctl> || rctl = 0L<endpointctl> then
        endpointRevoke qctl |> ignore
        endpointRevoke rctl |> ignore
        kernelPanic "firmware link allocation"
    struct ({ Request = send; Reply = receive }, { Requests = recv; Replies = reply })

let fwMovePort (port: FwPort) child keepTransfer =
    if port.Request = 0L<sendendpoint> then Some fwNoPort
    else
        let send = endpointMoveSend port.Request child keepTransfer
        let recv = endpointMoveRecv port.Reply child keepTransfer
        if send = 0L<sendendpoint> || recv = 0L<recvendpoint> then None
        else Some { Request = send; Reply = recv }

let fwClosePort (port: FwPort) =
    endpointCloseSend port.Request |> ignore
    endpointCloseRecv port.Reply |> ignore

let fwMoveService (port: FwServicePort) child =
    let recv = endpointMoveRecv port.Requests child false
    let send = endpointMoveSend port.Replies child false
    if recv = 0L<recvendpoint> || send = 0L<sendendpoint> then None
    else Some { Requests = recv; Replies = send }

let fwRequestEvent (port: FwServicePort) = endpointRecvEvent port.Requests
let fwRequestSender (port: FwServicePort) = endpointSenderForRecv port.Requests
let fwCloseService (port: FwServicePort) = endpointCloseSend port.Replies |> ignore

let fwReadRequest (port: FwServicePort) length =
    match WireIpc.receive port.Requests length with
    | None -> None
    | Some frame ->
        match RequestCodec.tryDecode frame with
        | Some (Firmware.Load (expires, name)) -> Some (struct (expires * 1L<deadline>, WireIpc.handle name))
        | None ->
            WireIpc.discard frame
            None

// The endpoint owns the reference in transit, including on disconnect.
let fwRespond (port: FwServicePort) sender result =
    let response =
        if result > 0 then Firmware.Loaded (WireIpc.share result)
        else Firmware.Failed result
    let sent = WireIpc.trySend port.Replies sender (ResponseCodec.encode response)
    if result > 0 then bufRelease result
    if not sent then fwCloseService port

// Process-local connection state. After a timeout, drain its eventual reply
// before issuing another request. A timed-out call cannot consume a later
// response or build up an unbounded queue of pending buffer grants.
type FwClient = private { Port: FwPort; mutable Pending: int }

let fwClientOpen port = { Port = port; Pending = 0 }

let private fwAwait (client: FwClient) deadline =
    let reply = syncUntil (endpointRecvEvent client.Port.Reply) deadline
    if reply = NOT_READY then FW_ETIMEDOUT
    else
        let sender = client.Pending
        client.Pending <- 0
        if reply = ENDPOINT_CLOSED then FW_ENOTCONN
        else
            match WireIpc.receive client.Port.Reply reply with
            | None -> FW_EIO
            | Some frame ->
                if endpointSenderForRecv client.Port.Reply <> sender then
                    WireIpc.discard frame
                    FW_ENOTCONN
                else
                    match ResponseCodec.tryDecode frame with
                    | Some (Firmware.Loaded data) -> WireIpc.handle data
                    | Some (Firmware.Failed status) when status < 0 -> status
                    | _ ->
                        WireIpc.discard frame
                        FW_EIO

// Load firmware/<name> using only this connection. Positive results are
// caller-owned buf handles (bufLen is the exact file size; use bufRelease).
let fwLoad (client: FwClient) (name: string) (timeoutUs: int) =
    let n = name.Length
    let mutable ascii = true
    let mutable i = 0
    while i < n && ascii do
        ascii <- int name.[i] <= 127
        i <- i + 1
    if n = 0 || n > int FW_NAME_MAX || not ascii then FW_EINVAL
    else
        let deadline = if timeoutUs > 0 then deadlineInUs (int64 timeoutUs * 1L<us>) else deadlineNever
        if client.Pending <> 0 then
            let old = fwAwait client deadline
            if old > 0 then bufRelease old
        let tx = client.Port.Request
        let serial = endpointReceiverForSend tx
        if client.Pending <> 0 || deadlinePassed deadline then FW_ETIMEDOUT
        elif serial <= 0 || endpointSenderForRecv client.Port.Reply <> serial then FW_ENOTCONN
        else
            let q = bufAlloc n
            if q = 0 then FW_ENOMEM
            else
                let p = bufAddrK (bufH q)
                for j in 0 .. n - 1 do kWr8 p (j * 1<bytes>) (int name.[j])
                let request = Firmware.Load (int64 deadline, WireIpc.share q)
                let sent = WireIpc.trySend tx serial (RequestCodec.encode request)
                bufRelease q
                if not sent then FW_ENOTCONN
                else
                    client.Pending <- serial
                    fwAwait client deadline
