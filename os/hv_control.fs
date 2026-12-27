[<AutoOpen>]
module HvControl


type VmServer = { Commands: RecvEndpoint; Responses: SendEndpoint }
type VmLink =
    { Requests: SendEndpoint; Replies: RecvEndpoint
      RequestCtl: EndpointCtl; ReplyCtl: EndpointCtl
      mutable Connected: bool }

type VmOwner = { Peer: VmLink; Worker: ProcIdentity }

// A crashed guest still owns the slot; only reset or destroy can leave
// this state. Distinct from a failed management connection or retired VM.
let vmCrashed = 6

// Kernel acceptance client only: inject the guest fixture's one-byte
// UART stimulus. This operation is not on the ring-3 operator allowlist.
let vmLifecycleInput = 19<vmop>
let vmAwaitBeat = 21<vmop>
let vmAwaitNetwork = 22<vmop>
let vmAwaitChange = 23<vmop>
let vmAwaitStopped = 24<vmop>

let vmLinkOpen () =
    let struct (qc, q, commands) = endpointCreate 8
    let struct (rc, responses, r) = endpointCreate 8
    let peer = { Requests = q; Replies = r; RequestCtl = qc; ReplyCtl = rc
                 Connected = int64 qc <> 0L && int64 rc <> 0L }
    struct (peer, { Commands = commands; Responses = responses })

let vmLinkClose (peer: VmLink) =
    peer.Connected <- false
    if int64 peer.RequestCtl <> 0L then endpointRevoke peer.RequestCtl |> ignore
    if int64 peer.ReplyCtl <> 0L then endpointRevoke peer.ReplyCtl |> ignore

let vmBindServer (server: VmServer) (child: ProcIdentity) =
    let commands = endpointMoveRecv server.Commands child false
    let responses = endpointMoveSend server.Responses child false
    if int64 commands = 0L || int64 responses = 0L then None
    else Some { Commands = commands; Responses = responses }

let vmReply (port: VmServer) (value: int) =
    endpointTrySend port.Responses value = 1

let vmRpc (peer: VmLink) (op: int<vmop>) (selector: int) =
    if not peer.Connected then vmFailed
    elif selector < 0 || selector > 0x7FFFFF || int op <= 0 || int op > 255 then vmDenied
    else
        let word = (selector <<< 8) ||| int op
        let answer =
            if endpointTrySend peer.Requests word <> 1 then endpointTryRecv peer.Replies
            else
                let timeout =
                    if op = vmAwaitBeat || op = vmAwaitNetwork || op = vmAwaitChange then 90000L<ms>
                    elif op = vmAwaitStopped then 20000L<ms>
                    else 30000L<ms>
                syncUntil (endpointRecvEvent peer.Replies) (deadlineInMs timeout)
        if answer >= 0 then answer
        else
            vmLinkClose peer
            vmFailed

let vmOwnerClose (owner: VmOwner) =
    vmLinkClose owner.Peer
    Proc.waitRetired owner.Worker (deadlineInMs 10000L<ms>)

// Count complete guest liveness records for the kernel test client only.
// A record is telemetry; it is never interpreted as a lifecycle request.
let vmBeatOffset = 0xD000<bytes>
let vmBeatEnabled = 0xD004<bytes>
let vmProbeOffset = 0xD008<bytes>
