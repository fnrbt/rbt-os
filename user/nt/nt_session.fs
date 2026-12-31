module NtSession

open Units
open NtObjects
open NtStatus

#if !HOST_TEST
let teb = 0x8000050000L<userva>
#endif
let sectionToken = 0x70000000L

#if !HOST_TEST
// The view is private to one ring-3 host. Only the composer owns the page.
type View = { Frame: KPtr; mutable Open: bool; Arena: NtPrivate.Arena; Upstream: bool }

let private disconnect tx rx =
    endpointCloseSend tx |> ignore
    endpointCloseRecv rx |> ignore
    u32ToI64 (int invalidHandle)

// Cold legacy 0x67 Exchange-page fallback. Direct NT processes use `callRing`
// over a mapped 35-page `rbt_ring` SPSC transport (0 syscalls while active).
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
#endif

let private sessionNowUs () : int64<us> =
#if HOST_TEST
    System.Diagnostics.Stopwatch.GetTimestamp() * 1000000L / System.Diagnostics.Stopwatch.Frequency * 1L<us>
#else
    nowUs ()
#endif

let private packReply (code: int<status>) (value: int) : int64 =
    let lo = int64 (uint32 (int code))
    let hi = int64 (uint32 value) <<< 32
    lo ||| hi

// One pending operation per bound endpoint. No client-supplied identity,
// pointer, response channel or directory selector is part of the wire format.
type Peer =
    { Session: Session; Dispatch: NtDispatchPort.Port
#if !HOST_TEST
      Requests: RecvEndpoint; Replies: SendEndpoint; Serial: int
#endif
      HasSection: bool; Buffer: byte[]; mutable Pending: int<handle>; mutable Closed: bool
      mutable SectionIssued: bool; mutable SectionLive: bool; mutable WaitCount: int
      mutable Denied: int; mutable Invalid: int; mutable Sets: int
      mutable RingCallsServed: int64
      mutable OnRetire: (unit -> unit) option }

#if !HOST_TEST
let bind session requests replies serial hasSection =
    { Session = session; Dispatch = NtDispatchPort.newPort ()
      Requests = requests; Replies = replies; Serial = serial
      HasSection = hasSection; Buffer = Array.zeroCreate 64; Pending = 0<handle>; Closed = false
      SectionIssued = false; SectionLive = false; WaitCount = 0; Denied = 0; Invalid = 0; Sets = 0
      RingCallsServed = 0L
      OnRetire = None }
#endif

/// Bind a session peer strictly for zero-syscall `rbt_ring` service (no legacy
/// kernel IPC endpoints, no `0x67` Exchange traps).
let bindRing session hasSection : Peer =
    { Session = session; Dispatch = NtDispatchPort.newPort ()
#if !HOST_TEST
      Requests = 0L<recvendpoint>; Replies = 0L<sendendpoint>; Serial = 0
#endif
      HasSection = hasSection; Buffer = Array.zeroCreate 64; Pending = 0<handle>; Closed = false
      SectionIssued = false; SectionLive = false; WaitCount = 0; Denied = 0; Invalid = 0; Sets = 0
      RingCallsServed = 0L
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
        NtDispatchPort.retire peer.Dispatch (sessionNowUs ())
        rundown peer.Session
#if !HOST_TEST
        if int64 peer.Requests <> 0L then endpointCloseRecv peer.Requests |> ignore
        if int64 peer.Replies <> 0L then endpointCloseSend peer.Replies |> ignore
#endif
        match cleanup with
        | Some f -> f ()
        | None -> ()

let private recordStats (peer: Peer) (code: int<status>) : unit =
    if code = accessDenied then peer.Denied <- peer.Denied + 1
    if code = invalidParameter then peer.Invalid <- peer.Invalid + 1

/// Pure-buffer dispatch of a single NT session request (12..64 bytes).
/// Returns `struct (completed, code, value)`: when `completed = false`, the
/// operation is pending in `peer.Pending` until `advanceRing`/`expireRing`.
let dispatchBuffer (peer: Peer) (data: byte[]) (length: int) (now: int64<us>) : struct (bool * int<status> * int) =
    if peer.Closed then struct (true, invalidHandle, 0)
    elif length < 12 || length > 64 || isNull data || length > data.Length then
        recordStats peer invalidParameter
        struct (true, invalidParameter, 0)
    else
        let op = int data.[0]
        let word0 = int (NtRingTransport.readU32LE data 0)
        let word4 = int (NtRingTransport.readU32LE data 4)
        let word8 = int (NtRingTransport.readU32LE data 8)
        let fixedSectionHeader = (op = 8 || (op = 6 && peer.SectionLive)) && length = 12 && word0 = op
        if fixedSectionHeader && op = 8 && word4 = 0 && word8 = 6 then
            if not peer.HasSection || peer.SectionIssued then
                recordStats peer accessDenied
                struct (true, accessDenied, 0)
            else
                peer.SectionIssued <- true
                peer.SectionLive <- true
                struct (true, success, int sectionToken)
        elif fixedSectionHeader && op = 6 && word4 = int sectionToken && word8 = 0 then
            peer.SectionLive <- false
            struct (true, success, 0)
        else
            let struct (code, value) = NtDispatchPort.dispatch peer.Dispatch peer.Session data (length * 1<bytes>) now
            if code = NtDispatcher.pending then
                peer.Pending <- value * 1<handle>
                if op = 7 then peer.WaitCount <- peer.WaitCount + 1
                struct (false, code, value)
            else
                if op = 3 && code = success then peer.Sets <- peer.Sets + 1
                recordStats peer code
                struct (true, code, value)

// ---- Zero-syscall rbt_ring client & server transport (replaces 0x67) --------

let private sendRingReply (peer: Peer) (server: NtRingTransport.Endpoint) (code: int<status>) (value: int) : bool =
    peer.Pending <- 0<handle>
    let replyBuf = Array.zeroCreate<byte> 8
    NtRingTransport.writeU32LE replyBuf 0 (uint32 (int code))
    NtRingTransport.writeU32LE replyBuf 4 (uint32 value)
    let rc = NtRingTransport.trySend server NtRingTransport.TagNtSessionResp replyBuf
    if rc < 0 then
        retire peer
        NtRingTransport.disconnect server
        false
    else
        peer.RingCallsServed <- peer.RingCallsServed + 1L
        true

/// Client-side zero-syscall NT session call over `rbt_ring` (replaces `0x67`).
/// Returns the exact 64-bit `(status | (value <<< 32))` reply word.
let callRing (client: NtRingTransport.Endpoint) (record: byte[]) (offset: int) (length: int) (spinLimit: int) : int64 =
    if offset < 0 || length < 12 || length > 64 || isNull record || offset > record.Length - length then
        packReply invalidParameter 0
    else
        let struct (rc, resp) =
            NtRingTransport.transact client NtRingTransport.TagNtSessionReq record offset length NtRingTransport.TagNtSessionResp spinLimit
        if rc <> 8 || resp.Length < 8 then packReply invalidHandle 0
        else NtRingTransport.readI64LE resp 0

/// Server-side zero-syscall `rbt_ring` pump for `NtSession.Peer`.
/// Drains up to 16 queued NT session requests in one batch with ZERO `0x67`
/// syscalls and ZERO `0x10B0` doorbells while the client is active!
/// Returns the number of requests processed in this pump.
let pumpRing (peer: Peer) (server: NtRingTransport.Endpoint) : int =
    if peer.Closed then 0
    else
        let now = sessionNowUs ()
        let mutable served = 0
        let mutable keepGoing = true
        while keepGoing && not peer.Closed && served < NtRingTransport.SlotCount do
            if peer.Pending <> 0<handle> then
                let code = NtDispatchPort.advance peer.Dispatch peer.Session peer.Pending now
                if code <> NtDispatcher.pending then
                    recordStats peer code
                    if sendRingReply peer server code 0 then
                        served <- served + 1
                    else
                        keepGoing <- false
                else
                    keepGoing <- false
            else
                let struct (rc, tag, payload) = NtRingTransport.tryRecv server
                if rc = NtRingTransport.ErrAgain then
                    keepGoing <- false
                elif rc < 0 then
                    retire peer
                    keepGoing <- false
                elif tag <> NtRingTransport.TagNtSessionReq || rc < 12 || rc > 64 then
                    retire peer
                    NtRingTransport.disconnect server
                    keepGoing <- false
                else
                    let struct (completed, code, value) = dispatchBuffer peer payload rc now
                    if completed then
                        if sendRingReply peer server code value then
                            served <- served + 1
                        else
                            keepGoing <- false
                    else
                        keepGoing <- false
        served

let expireRing (peer: Peer) (server: NtRingTransport.Endpoint) : bool =
    if peer.Closed || peer.Pending = 0<handle> then false
    else
        let code = NtDispatchPort.expireSingle peer.Dispatch peer.Pending (sessionNowUs ())
        if code <> NtDispatcher.pending then
            recordStats peer code
            sendRingReply peer server code 0
        else false

#if !HOST_TEST
let private reply peer scratch (code: int<status>) (value: int) =
    peer.Pending <- 0<handle>
    recordStats peer code
    kWr32 scratch 0<bytes> (int code)
    kWr32 scratch 4<bytes> value
    if endpointTrySendRecordTo peer.Replies peer.Serial scratch 8<bytes> <> 1 then retire peer

let private request peer scratch n =
    let data = peer.Buffer
    for i = 0 to n - 1 do data.[i] <- byte (kRd8 scratch (i * 1<bytes>))
    let struct (completed, code, value) = dispatchBuffer peer data n (nowUs ())
    if completed then reply peer scratch code value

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
#endif
