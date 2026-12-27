module NtSession

open NtObjects
open NtStatus

let teb = 0x8000050000L<userva>
let sectionToken = 0x70000000L

// The view is private to one ring-3 host. Only the composer owns the page.
type View = { Frame: KPtr; mutable Open: bool; Arena: NtPrivate.Arena; Upstream: bool }

let private disconnect tx rx =
    endpointCloseSend tx |> ignore
    endpointCloseRecv rx |> ignore
    u32ToI64 (int invalidHandle)

// The sender is stopped. Copy only the declared bytes, not the remainder of
// its exchange page. A failed reply retires both directions before reuse.
let call (view: View) tx rx page offset length scratch =
    if offset < 0L || length < 12L || length > 64L || offset > int64 pageBytes - length then
        u32ToI64 (int invalidParameter)
    else
        let peer = endpointReceiverForSend tx
        let source = kAdd page (int offset * 1<bytes>)
        if peer <= 0 || endpointSenderForRecv rx <> peer ||
           endpointTrySendBytesTo tx peer source (int length * 1<bytes>) <> 1 then disconnect tx rx
        else
            let size = syncUntil (endpointRecvEvent rx) (deadlineInMs 10000L<ms>)
            if size <> 8 || endpointReadRecord rx scratch 8<bytes> <> 1 then disconnect tx rx
            else
                let reply = kRd64 scratch 0<bytes>
                if reply = (sectionToken <<< 32) && kRd8 source 0<bytes> = 8 then view.Open <- true
                elif reply = 0L && kRd8 source 0<bytes> = 6 && kRd32 source 4<bytes> = int sectionToken then
                    view.Open <- false
                reply

// One pending operation per bound endpoint. No client-supplied identity,
// pointer, response channel or directory selector is part of the wire format.
type Peer =
    { Session: Session; Dispatch: NtDispatchPort.Port
      Requests: RecvEndpoint; Replies: SendEndpoint; Serial: int
      HasSection: bool; Buffer: byte[]; mutable Pending: int<handle>; mutable Closed: bool
      mutable SectionIssued: bool; mutable SectionLive: bool; mutable WaitCount: int
      mutable Denied: int; mutable Invalid: int; mutable Sets: int
      mutable OnRetire: (unit -> unit) option }

let bind session requests replies serial hasSection =
    { Session = session; Dispatch = NtDispatchPort.newPort ()
      Requests = requests; Replies = replies; Serial = serial
      HasSection = hasSection; Buffer = Array.zeroCreate 64; Pending = 0<handle>; Closed = false
      SectionIssued = false; SectionLive = false; WaitCount = 0; Denied = 0; Invalid = 0; Sets = 0
      OnRetire = None }

/// Register an optional deterministic teardown hook invoked once on retire
/// (e.g. closing an attached NtServices/NtVfsBridge session).
let setOnRetire (peer: Peer) (hook: unit -> unit) =
    peer.OnRetire <- Some hook

let retire (peer: Peer) =
    if not peer.Closed then
        peer.Closed <- true
        peer.Pending <- 0<handle>
        peer.SectionLive <- false
        let cleanup = peer.OnRetire
        peer.OnRetire <- None
        NtDispatchPort.retire peer.Dispatch (nowUs ())
        rundown peer.Session
        endpointCloseRecv peer.Requests |> ignore
        endpointCloseSend peer.Replies |> ignore
        match cleanup with
        | Some f -> f ()
        | None -> ()

let private reply peer scratch (code: int<status>) (value: int) =
    peer.Pending <- 0<handle>
    if code = accessDenied then peer.Denied <- peer.Denied + 1
    if code = invalidParameter then peer.Invalid <- peer.Invalid + 1
    kWr32 scratch 0<bytes> (int code)
    kWr32 scratch 4<bytes> value
    if endpointTrySendRecordTo peer.Replies peer.Serial scratch 8<bytes> <> 1 then retire peer

let private request peer scratch n =
    let op = kRd8 scratch 0<bytes>
    let fixedSectionHeader = (op = 8 || (op = 6 && peer.SectionLive)) &&
                             n = 12 && kRd32 scratch 0<bytes> = op
    if fixedSectionHeader && op = 8 && kRd32 scratch 4<bytes> = 0 && kRd32 scratch 8<bytes> = 6 then
        if not peer.HasSection || peer.SectionIssued then reply peer scratch accessDenied 0
        else
            peer.SectionIssued <- true
            peer.SectionLive <- true
            reply peer scratch success (int sectionToken)
    elif fixedSectionHeader && op = 6 && kRd32 scratch 4<bytes> = int sectionToken && kRd32 scratch 8<bytes> = 0 then
        peer.SectionLive <- false
        reply peer scratch success 0
    else
        let data = peer.Buffer
        data.[0] <- byte op
        for i = 1 to n - 1 do data.[i] <- byte (kRd8 scratch (i * 1<bytes>))
        let struct (code, value) = NtDispatchPort.dispatch peer.Dispatch peer.Session data (n * 1<bytes>) (nowUs ())
        if code = NtDispatcher.pending then
            peer.Pending <- value * 1<handle>
            if op = 7 then peer.WaitCount <- peer.WaitCount + 1
        else
            if op = 3 && code = success then peer.Sets <- peer.Sets + 1
            reply peer scratch code value

let input peer = if peer.Closed then Never else EndpointReadable peer.Requests

let nextWake peer limit =
    let due = NtDispatchPort.pendingUntil peer.Dispatch peer.Pending
    if peer.Closed || due = NtDispatcher.infiniteDeadline then limit
    else deadlineEarliest limit (deadlineAtUs due)

let pump peer scratch =
    if not peer.Closed then
        let n = endpointTryRecv peer.Requests
        if n = ENDPOINT_CLOSED then retire peer
        elif peer.Pending <> 0<handle> then
            if n <> -1 then retire peer
            else
                let code = NtDispatchPort.advance peer.Dispatch peer.Session peer.Pending (nowUs ())
                if code <> NtDispatcher.pending then reply peer scratch code 0
        elif n <> -1 then
            if n < 12 || n > 64 || endpointReadRecord peer.Requests scratch (((n+3)/4) * 4<bytes>) <> 1 then retire peer
            else request peer scratch n

let expire peer scratch =
    if peer.Pending <> 0<handle> then
        let code = NtDispatchPort.expireSingle peer.Dispatch peer.Pending (nowUs ())
        if code <> NtDispatcher.pending then reply peer scratch code 0
