[<AutoOpen>]
module FwClient

let FW_OK = 0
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
let FWQ_NAME = 8<bytes> // absolute deadline, then name bytes (length from bufLen)

[<Struct>]
type FwPort = private { Request: SendEndpoint; Reply: RecvEndpoint }

[<Struct>]
type FwServicePort = private { Requests: RecvEndpoint; Replies: SendEndpoint }

let fwNoPort : FwPort = { Request = 0L<sendendpoint>; Reply = 0L<recvendpoint> }
let fwPortValid (port: FwPort) = port.Request <> 0L<sendendpoint>

// Exactly one in-flight request and one response per connection. No message
// contains a return address; the two directions are wired as a unit.
let fwLink () =
    let struct (qctl, send, recv) = endpointCreate 2
    let struct (rctl, reply, receive) = endpointCreate 2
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

// Publish to the authenticated recipient or drop the unpublished reference.
// On success the pending grant belongs solely to that recipient.
let fwSendOwnedBuffer tx receiver buf =
    if receiver <= 0 || bufGiveTo buf receiver <> 1 then
        bufRelease buf
        FW_ENOTCONN
    elif endpointTrySendTo tx receiver buf = 1 then FW_OK
    else
        bufCancelGrant buf receiver
        FW_ENOTCONN

let fwRequestEvent (port: FwServicePort) = endpointRecvEvent port.Requests
let fwRequestSender (port: FwServicePort) = endpointSenderForRecv port.Requests
let fwCloseService (port: FwServicePort) = endpointCloseSend port.Replies |> ignore

// A positive result names the pending grant the provider must cancel if
// the client disconnects without consuming its response.
let fwRespond (port: FwServicePort) sender result =
    if result > 0 then
        if fwSendOwnedBuffer port.Replies sender result = FW_OK then result else 0
    else
        endpointTrySendTo port.Replies sender (-result) |> ignore
        0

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
        elif reply >= bufMax then
            if bufTakeFrom reply sender = 1 then reply else FW_EIO
        elif reply > 0 then -reply
        else FW_EIO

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
            let q = bufAlloc (int FWQ_NAME + n)
            if q = 0 then FW_ENOMEM
            else
                let p = bufAddrK (bufH q)
                kWrDeadline p 0<bytes> deadline
                for j in 0 .. n - 1 do
                    kWr8 p (FWQ_NAME + j * 1<bytes>) (int name.[j])
                let sent = fwSendOwnedBuffer tx serial q
                if sent <> FW_OK then sent
                else
                    client.Pending <- serial
                    fwAwait client deadline
