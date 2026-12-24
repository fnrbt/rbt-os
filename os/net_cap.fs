module NetCap

// ============================================================================
// Capability-scoped TCP / network service ("Net/1") over CapRpc.
//
// Wraps a NetBackend record so both the ring-0 NetSvc adapter (ofNetEndpoint,
// gated under #if RBT && !HOST_TEST) and host unit tests share the exact same
// dispatch, validation, port bounds checking, per-service socket table
// isolation, and close-all-on-drop/revoke logic.
//
// Methods:
//   2 "tcp_listen"  (Word -> Word):
//       arg: port (1..65535)
//       res: local socket handle (>= 1L)
//   3 "tcp_accept"  (Word -> Record):
//       arg: listener socket handle
//       res: { ready: bool; sock: word; ip: word; port: word }
//   4 "tcp_recv"    (Tuple -> Record):
//       arg: (client socket handle, maxLen in 0..65536)
//       res: { ready: bool; eof: bool; data: bytes }
//   5 "tcp_send"    (Tuple -> Word):
//       arg: (client socket handle, payload bytes <= 65536)
//       res: bytes sent
//   6 "tcp_close"   (Word -> Empty):
//       arg: socket handle owned by this Net/1 instance
//       res: Empty
//   7 "tcp_poll"    (Tuple -> Word):
//       arg: (socket handle, event mask)
//       res: revents bitmask (POLLIN=0x01, POLLOUT=0x04, POLLHUP=0x10, POLLNVAL=0x20)
//   8 "status"      (Empty -> Record):
//       arg: Empty
//       res: { ip: word; gateway: word; configured: bool; link_mbps: word }
//
// Security invariants:
//   - No ambient network authority: each Net/1 capability holds its own
//     private socket table mapping monotonic non-reused local handles to
//     backend socket IDs.
//   - Handles opened or accepted on one Net/1 instance can never be used,
//     polled, or closed through another Net/1 instance (CapRpc.unknown).
//   - Dropping (method 1) or revoking the capability marks it dead and
//     closes every open socket owned by that instance exactly once.
// ============================================================================

[<Literal>]
let maxSockets = 64

[<Literal>]
let maxRecvBytes = 65536

[<Literal>]
let maxSendBytes = 65536

[<Literal>]
let pollIn = 1

[<Literal>]
let pollOut = 4

[<Literal>]
let pollHup = 16

[<Literal>]
let pollNval = 32

type NetCapResult<'T> =
    | Ok of 'T
    | Err of int

type NetStatus = {
    LocalIp: uint32
    GatewayIp: uint32
    Configured: bool
    LinkMbps: int
}

type NetAcceptResult = {
    Handle: int64
    RemoteIp: uint32
    RemotePort: int
}

type NetBackend = {
    TcpListen: int -> NetCapResult<int64>
    TcpAccept: int64 -> NetCapResult<NetAcceptResult option>
    TcpRecv: int64 -> int -> NetCapResult<byte[] option>
    TcpSend: int64 -> byte[] -> NetCapResult<int>
    TcpClose: int64 -> unit
    TcpPoll: int64 -> int -> int
    Status: unit -> NetCapResult<NetStatus>
    CloseAll: unit -> unit
}

#if !HOST_TEST

type private SockEntry = {
    mutable LocalHandle: int64
    mutable BackendId: int64
    mutable IsListen: bool
    mutable Active: bool
}

/// Expose a NetBackend as a "Net/1" CapRpc capability paired with an explicit
/// revoke callback. Calling either the revoke callback or CapRpc method 1
/// (drop) permanently invalidates the service and closes all owned sockets.
let ofBackendWithRevoke (backend: NetBackend) : CapRpc.Value * (unit -> unit) =
    let table = ResizeArray<SockEntry>(16)
    let mutable nextHandle = 1L
    let mutable revoked = false

    let findSlot (localHandle: int64) : int =
        if localHandle <= 0L then -1
        else
            let mutable i = 0
            let mutable found = -1
            while i < table.Count && found < 0 do
                let e = table.[i]
                if e.Active && e.LocalHandle = localHandle then found <- i
                i <- i + 1
            found

    let activeCount () : int =
        let mutable n = 0
        let mutable i = 0
        while i < table.Count do
            if table.[i].Active then n <- n + 1
            i <- i + 1
        n

    let allocHandle (backendId: int64) (isListen: bool) : int64 =
        if activeCount () >= maxSockets then -1L
        else
            let h = nextHandle
            if nextHandle < 0x7FFFFFFFFFFFFFFEL then
                nextHandle <- nextHandle + 1L
            let mutable freeIdx = -1
            let mutable i = 0
            while i < table.Count && freeIdx < 0 do
                if not table.[i].Active then freeIdx <- i
                i <- i + 1
            let entry = { LocalHandle = h; BackendId = backendId; IsListen = isListen; Active = true }
            if freeIdx >= 0 then table.[freeIdx] <- entry
            else table.Add entry
            h

    let revoke () : unit =
        if not revoked then
            revoked <- true
            for i = 0 to table.Count - 1 do
                let e = table.[i]
                if e.Active then
                    e.Active <- false
                    backend.TcpClose e.BackendId
                    e.BackendId <- -1L
                    e.LocalHandle <- 0L
            backend.CloseAll ()

    let cap =
        CapRpc.serviceWithDrop "Net/1" revoke [|
            CapRpc.methodOf 2 "tcp_listen" CapRpc.wordKind CapRpc.wordKind (fun arg ->
                if revoked then CapRpc.Error CapRpc.denied
                else
                    match arg with
                    | CapRpc.Word port64 ->
                        if port64 < 1L || port64 > 65535L then CapRpc.Error CapRpc.badType
                        elif activeCount () >= maxSockets then CapRpc.Error CapRpc.exhausted
                        else
                            match backend.TcpListen (int port64) with
                            | Err code -> CapRpc.Error code
                            | Ok rawId ->
                                let h = allocHandle rawId true
                                if h <= 0L then
                                    backend.TcpClose rawId
                                    CapRpc.Error CapRpc.exhausted
                                else
                                    CapRpc.Word h
                    | _ -> CapRpc.Error CapRpc.badType)

            CapRpc.methodOf 3 "tcp_accept" CapRpc.wordKind CapRpc.recordKind (fun arg ->
                if revoked then CapRpc.Error CapRpc.denied
                else
                    match arg with
                    | CapRpc.Word listenHandle ->
                        let slot = findSlot listenHandle
                        if slot < 0 then CapRpc.Error CapRpc.unknown
                        elif not table.[slot].IsListen then CapRpc.Error CapRpc.badType
                        else
                            match backend.TcpAccept table.[slot].BackendId with
                            | Err code -> CapRpc.Error code
                            | Ok None ->
                                CapRpc.Record [|
                                    ("ready", CapRpc.Bool false)
                                    ("sock", CapRpc.Word 0L)
                                    ("ip", CapRpc.Word 0L)
                                    ("port", CapRpc.Word 0L)
                                |]
                            | Ok (Some accepted) ->
                                let h = allocHandle accepted.Handle false
                                if h <= 0L then
                                    backend.TcpClose accepted.Handle
                                    CapRpc.Error CapRpc.exhausted
                                else
                                    CapRpc.Record [|
                                        ("ready", CapRpc.Bool true)
                                        ("sock", CapRpc.Word h)
                                        ("ip", CapRpc.Word (int64 accepted.RemoteIp))
                                        ("port", CapRpc.Word (int64 accepted.RemotePort))
                                    |]
                    | _ -> CapRpc.Error CapRpc.badType)

            CapRpc.methodOf 4 "tcp_recv" CapRpc.tupleKind CapRpc.recordKind (fun arg ->
                if revoked then CapRpc.Error CapRpc.denied
                else
                    match arg with
                    | CapRpc.Tuple items when items.Length = 2 ->
                        match items.[0], items.[1] with
                        | CapRpc.Word sockHandle, CapRpc.Word maxLen64 ->
                            if maxLen64 < 0L || maxLen64 > int64 maxRecvBytes then
                                CapRpc.Error CapRpc.badType
                            else
                                let slot = findSlot sockHandle
                                if slot < 0 then CapRpc.Error CapRpc.unknown
                                elif table.[slot].IsListen then CapRpc.Error CapRpc.badType
                                else
                                    match backend.TcpRecv table.[slot].BackendId (int maxLen64) with
                                    | Err code -> CapRpc.Error code
                                    | Ok None ->
                                        let emptyFb = CapRpc.freezeBytes [||]
                                        if emptyFb = noFrozenBuf then CapRpc.Error CapRpc.exhausted
                                        else
                                            CapRpc.Record [|
                                                ("ready", CapRpc.Bool false)
                                                ("eof", CapRpc.Bool false)
                                                ("data", CapRpc.Bytes emptyFb)
                                            |]
                                    | Ok (Some data) ->
                                        let isEof = (data.Length = 0)
                                        let fb = CapRpc.freezeBytes data
                                        if fb = noFrozenBuf then CapRpc.Error CapRpc.exhausted
                                        else
                                            CapRpc.Record [|
                                                ("ready", CapRpc.Bool true)
                                                ("eof", CapRpc.Bool isEof)
                                                ("data", CapRpc.Bytes fb)
                                            |]
                        | _ -> CapRpc.Error CapRpc.badType
                    | _ -> CapRpc.Error CapRpc.badType)

            CapRpc.methodOf 5 "tcp_send" CapRpc.tupleKind CapRpc.wordKind (fun arg ->
                if revoked then CapRpc.Error CapRpc.denied
                else
                    match arg with
                    | CapRpc.Tuple items when items.Length = 2 ->
                        match items.[0], items.[1] with
                        | CapRpc.Word sockHandle, CapRpc.Bytes fb ->
                            let slot = findSlot sockHandle
                            if slot < 0 then CapRpc.Error CapRpc.unknown
                            elif table.[slot].IsListen then CapRpc.Error CapRpc.badType
                            else
                                match CapRpc.frozenToBytes fb with
                                | None -> CapRpc.Error CapRpc.badType
                                | Some payload when payload.Length > maxSendBytes ->
                                    CapRpc.Error CapRpc.badType
                                | Some payload ->
                                    if payload.Length = 0 then CapRpc.Word 0L
                                    else
                                        match backend.TcpSend table.[slot].BackendId payload with
                                        | Err code -> CapRpc.Error code
                                        | Ok sent -> CapRpc.Word (int64 sent)
                        | _ -> CapRpc.Error CapRpc.badType
                    | _ -> CapRpc.Error CapRpc.badType)

            CapRpc.methodOf 6 "tcp_close" CapRpc.wordKind CapRpc.emptyKind (fun arg ->
                if revoked then CapRpc.Error CapRpc.denied
                else
                    match arg with
                    | CapRpc.Word sockHandle ->
                        let slot = findSlot sockHandle
                        if slot < 0 then CapRpc.Error CapRpc.unknown
                        else
                            let e = table.[slot]
                            e.Active <- false
                            let rawId = e.BackendId
                            e.BackendId <- -1L
                            e.LocalHandle <- 0L
                            backend.TcpClose rawId
                            CapRpc.Empty
                    | _ -> CapRpc.Error CapRpc.badType)

            CapRpc.methodOf 7 "tcp_poll" CapRpc.tupleKind CapRpc.wordKind (fun arg ->
                if revoked then CapRpc.Error CapRpc.denied
                else
                    match arg with
                    | CapRpc.Tuple items when items.Length = 2 ->
                        match items.[0], items.[1] with
                        | CapRpc.Word sockHandle, CapRpc.Word mask64 ->
                            let slot = findSlot sockHandle
                            if slot < 0 then CapRpc.Error CapRpc.unknown
                            else
                                let rev = backend.TcpPoll table.[slot].BackendId (int mask64)
                                CapRpc.Word (int64 rev)
                        | _ -> CapRpc.Error CapRpc.badType
                    | _ -> CapRpc.Error CapRpc.badType)

            CapRpc.methodOf 8 "status" CapRpc.emptyKind CapRpc.recordKind (fun _ ->
                if revoked then CapRpc.Error CapRpc.denied
                else
                    match backend.Status () with
                    | Err code -> CapRpc.Error code
                    | Ok st ->
                        CapRpc.Record [|
                            ("ip", CapRpc.Word (int64 st.LocalIp))
                            ("gateway", CapRpc.Word (int64 st.GatewayIp))
                            ("configured", CapRpc.Bool st.Configured)
                            ("link_mbps", CapRpc.Word (int64 st.LinkMbps))
                        |])
        |]

    (cap, revoke)

/// Expose a NetBackend as a "Net/1" CapRpc capability (drop closes all sockets).
let ofBackend (backend: NetBackend) : CapRpc.Value =
    fst (ofBackendWithRevoke backend)

#endif

#if RBT && !HOST_TEST

type private EpSock = {
    mutable SockId: int64
    mutable IsListen: bool
    mutable Eof: bool
    mutable Closed: bool
    mutable RxOff: int
    RxChunks: ResizeArray<byte[]>
}

type private EpState = {
    Ep: NetEndpoint
    Socks: EpSock[]
    AcceptQueue: ResizeArray<struct (int64 * uint32 * int)>
    mutable Opened: bool
    mutable OpenAck: bool
    mutable LocalIp: uint32
    mutable GwIp: uint32
    mutable LinkMbps: int
    mutable HasLease: bool
    mutable ListenReplyReady: bool
    mutable ListenReplySock: int64
    mutable ListenReplyStatus: int64
    mutable EndpointClosed: bool
}

let private epFindSock (st: EpState) (sockId: int64) : EpSock option =
    let mutable found : EpSock option = None
    let mutable i = 0
    while i < st.Socks.Length && found.IsNone do
        if st.Socks.[i].SockId = sockId then found <- Some st.Socks.[i]
        i <- i + 1
    found

let private epAllocSock (st: EpState) (sockId: int64) (isListen: bool) : EpSock option =
    match epFindSock st sockId with
    | Some s ->
        s.IsListen <- isListen
        s.Eof <- false
        s.Closed <- false
        s.RxOff <- 0
        s.RxChunks.Clear()
        Some s
    | None ->
        let mutable found : EpSock option = None
        let mutable i = 0
        while i < st.Socks.Length && found.IsNone do
            if st.Socks.[i].SockId < 0L then
                let s = st.Socks.[i]
                s.SockId <- sockId
                s.IsListen <- isListen
                s.Eof <- false
                s.Closed <- false
                s.RxOff <- 0
                s.RxChunks.Clear()
                found <- Some s
            i <- i + 1
        found

let private epHandleMsg (st: EpState) (h: int) : unit =
    let m = netMsgOf h
    let op = int m.op
    if op = nmOpen then
        st.OpenAck <- true
    elif op = nmStatus then
        if m.status > 0L && m.ip <> 0L then
            st.LocalIp <- uint32 m.ip
            st.GwIp <- uint32 m.arg
            st.LinkMbps <- int m.arg3
            st.HasLease <- true
    elif op = nmTcpListen then
        st.ListenReplySock <- m.sock
        st.ListenReplyStatus <- m.status
        st.ListenReplyReady <- true
        if m.status = 0L && m.sock >= 0L then
            epAllocSock st m.sock true |> ignore
    elif op = nmTcpAccept then
        if m.status = 0L && m.arg >= 0L then
            epAllocSock st m.arg false |> ignore
            st.AcceptQueue.Add (struct (m.arg, uint32 m.ip, int (m.port &&& 0xFFFFL)))
    elif op = nmTcpData then
        let len = int m.len
        if len > 0 && len <= netMaxData then
            match epFindSock st m.sock with
            | Some s ->
                let chunk = Array.zeroCreate<byte> len
                let src = netData h
                let mutable k = 0
                while k < len do
                    chunk.[k] <- byte (kRd8 src (k * 1<bytes>))
                    k <- k + 1
                s.RxChunks.Add chunk
            | None -> ()
    elif op = nmTcpEof then
        match epFindSock st m.sock with
        | Some s -> s.Eof <- true
        | None -> ()
    elif op = nmTcpClosed then
        match epFindSock st m.sock with
        | Some s ->
            s.Closed <- true
            s.Eof <- true
        | None -> ()
    bufRelease h

let private epDrain (st: EpState) : unit =
    let mutable go = true
    while go && not st.EndpointClosed do
        let h = netTryRecv st.Ep
        if h <= 0 then go <- false
        else epHandleMsg st h

let private epWaitAndDrain (st: EpState) (ms: int64<ms>) : unit =
    if not st.EndpointClosed then
        let h = syncUntil (netRecvEvent st.Ep) (deadlineInMs ms)
        if h > 0 && netTake st.Ep h = 1 then
            epHandleMsg st h
        epDrain st

let private epEnsureOpen (st: EpState) : bool =
    if st.EndpointClosed then false
    elif st.OpenAck then true
    else
        if not st.Opened then
            if netOpen st.Ep = 1 then
                st.Opened <- true
        if not st.Opened then false
        else
            let lim = deadlineInMs 3000L<ms>
            while not st.OpenAck && not (deadlinePassed lim) do
                epDrain st
                if not st.OpenAck then
                    epWaitAndDrain st 20L<ms>
            st.OpenAck

let private epQueryStatus (st: EpState) : bool =
    if not (epEnsureOpen st) then false
    else
        epDrain st
        if st.HasLease then true
        else
            for nd = 0 to 3 do
                if not st.HasLease then
                    let h = netMsgAlloc nmStatus
                    if h > 0 then
                        let mutable m = netMsgOf h
                        m.nd <- int64 nd
                        if netSend st.Ep h = 1 then
                            let lim = deadlineInMs 50L<ms>
                            while not st.HasLease && not (deadlinePassed lim) do
                                epDrain st
                                if not st.HasLease then
                                    epWaitAndDrain st 5L<ms>
                        else
                            bufRelease h
            st.HasLease

let private epBackend (ep: NetEndpoint) : NetBackend =
    let socks = Array.init 16 (fun _ -> { SockId = -1L; IsListen = false; Eof = false; Closed = false; RxOff = 0; RxChunks = ResizeArray<byte[]>() })
    let st = {
        Ep = ep
        Socks = socks
        AcceptQueue = ResizeArray<struct (int64 * uint32 * int)>()
        Opened = false
        OpenAck = false
        LocalIp = 0u
        GwIp = 0u
        LinkMbps = 0
        HasLease = false
        ListenReplyReady = false
        ListenReplySock = -1L
        ListenReplyStatus = -1L
        EndpointClosed = false
    }

    let tcpListen (port: int) : NetCapResult<int64> =
        if st.EndpointClosed then Err CapRpc.closed
        elif not (epEnsureOpen st) then Err CapRpc.closed
        else
            epDrain st
            st.ListenReplyReady <- false
            let h = netMsgAlloc nmTcpListen
            if h <= 0 then Err CapRpc.exhausted
            else
                let mutable m = netMsgOf h
                m.port <- int64 port
                if netSend st.Ep h <> 1 then
                    bufRelease h
                    Err CapRpc.closed
                else
                    let lim = deadlineInMs 3000L<ms>
                    while not st.ListenReplyReady && not (deadlinePassed lim) do
                        epDrain st
                        if not st.ListenReplyReady then
                            epWaitAndDrain st 10L<ms>
                    if not st.ListenReplyReady then Err CapRpc.closed
                    elif st.ListenReplyStatus <> 0L then Err CapRpc.denied
                    else Ok st.ListenReplySock

    let tcpAccept (_listenId: int64) : NetCapResult<NetAcceptResult option> =
        if st.EndpointClosed then Err CapRpc.closed
        else
            epDrain st
            if st.AcceptQueue.Count = 0 then
                epWaitAndDrain st 5L<ms>
            if st.AcceptQueue.Count = 0 then Ok None
            else
                let struct (csock, cip, cport) = st.AcceptQueue.[0]
                st.AcceptQueue.RemoveAt 0
                Ok (Some { Handle = csock; RemoteIp = cip; RemotePort = cport })

    let tcpRecv (sockId: int64) (maxLen: int) : NetCapResult<byte[] option> =
        if st.EndpointClosed then Err CapRpc.closed
        else
            epDrain st
            match epFindSock st sockId with
            | None -> Err CapRpc.unknown
            | Some s ->
                if s.RxChunks.Count = 0 && not s.Eof && not s.Closed then
                    epWaitAndDrain st 2L<ms>
                if s.RxChunks.Count > 0 then
                    let want = if maxLen < maxRecvBytes then maxLen else maxRecvBytes
                    let tmp = Array.zeroCreate<byte> want
                    let mutable copied = 0
                    while copied < want && s.RxChunks.Count > 0 do
                        let ch = s.RxChunks.[0]
                        let avail = ch.Length - s.RxOff
                        let take = if avail < want - copied then avail else want - copied
                        let mutable i = 0
                        while i < take do
                            tmp.[copied + i] <- ch.[s.RxOff + i]
                            i <- i + 1
                        copied <- copied + take
                        s.RxOff <- s.RxOff + take
                        if s.RxOff >= ch.Length then
                            s.RxChunks.RemoveAt 0
                            s.RxOff <- 0
                    if copied = tmp.Length then Ok (Some tmp)
                    else
                        let out = Array.zeroCreate<byte> copied
                        let mutable i = 0
                        while i < copied do
                            out.[i] <- tmp.[i]
                            i <- i + 1
                        Ok (Some out)
                elif s.Eof || s.Closed then Ok (Some [||])
                else Ok None

    let tcpSend (sockId: int64) (data: byte[]) : NetCapResult<int> =
        if st.EndpointClosed then Err CapRpc.closed
        else
            epDrain st
            match epFindSock st sockId with
            | None -> Err CapRpc.unknown
            | Some s when s.Closed -> Err CapRpc.closed
            | Some _ ->
                if data.Length = 0 then Ok 0
                else
                    let chunk = if data.Length < netMaxData then data.Length else netMaxData
                    let h = netMsgAlloc nmTcpSend
                    if h <= 0 then Err CapRpc.exhausted
                    else
                        let mutable m = netMsgOf h
                        m.sock <- sockId
                        m.len <- int64 chunk
                        let dst = netData h
                        let mutable k = 0
                        while k < chunk do
                            kWr8 dst (k * 1<bytes>) (int data.[k])
                            k <- k + 1
                        if netSend st.Ep h = 1 then Ok chunk
                        else
                            bufRelease h
                            Err CapRpc.closed

    let tcpClose (sockId: int64) : unit =
        if not st.EndpointClosed then
            match epFindSock st sockId with
            | None -> ()
            | Some s ->
                let h = netMsgAlloc nmTcpClose
                if h > 0 then
                    let mutable m = netMsgOf h
                    m.sock <- sockId
                    if netSend st.Ep h <> 1 then bufRelease h
                s.SockId <- -1L
                s.IsListen <- false
                s.Eof <- true
                s.Closed <- true
                s.RxOff <- 0
                s.RxChunks.Clear()

    let tcpPoll (sockId: int64) (mask: int) : int =
        if st.EndpointClosed then pollNval
        else
            epDrain st
            match epFindSock st sockId with
            | None -> pollNval
            | Some s ->
                let checkReady () =
                    let mutable rev = 0
                    if s.IsListen then
                        if st.AcceptQueue.Count > 0 then rev <- rev ||| pollIn
                    else
                        if s.RxChunks.Count > 0 || s.Eof || s.Closed then rev <- rev ||| pollIn
                        if not s.Closed && (mask &&& pollOut) <> 0 then rev <- rev ||| pollOut
                        if s.Closed then rev <- rev ||| pollHup
                    rev
                let mutable rev = checkReady ()
                if rev = 0 then
                    epWaitAndDrain st 1L<ms>
                    rev <- checkReady ()
                rev

    let status () : NetCapResult<NetStatus> =
        if st.EndpointClosed then Err CapRpc.closed
        else
            let configured = epQueryStatus st
            Ok {
                LocalIp = st.LocalIp
                GatewayIp = st.GwIp
                Configured = configured
                LinkMbps = st.LinkMbps
            }

    let closeAll () : unit =
        if not st.EndpointClosed then
            for i = 0 to st.Socks.Length - 1 do
                let s = st.Socks.[i]
                if s.SockId >= 0L then
                    let h = netMsgAlloc nmTcpClose
                    if h > 0 then
                        let mutable m = netMsgOf h
                        m.sock <- s.SockId
                        if netSend st.Ep h <> 1 then bufRelease h
                    s.SockId <- -1L
                    s.RxChunks.Clear()
            st.EndpointClosed <- true
            netCloseEndpoint st.Ep

    { TcpListen = tcpListen
      TcpAccept = tcpAccept
      TcpRecv = tcpRecv
      TcpSend = tcpSend
      TcpClose = tcpClose
      TcpPoll = tcpPoll
      Status = status
      CloseAll = closeAll }

/// Wrap a ring-0 NetSvc NetEndpoint as a "Net/1" CapRpc capability paired with
/// an explicit revoke callback.
let ofNetEndpointWithRevoke (ep: NetEndpoint) : CapRpc.Value * (unit -> unit) =
    ofBackendWithRevoke (epBackend ep)

/// Wrap a ring-0 NetSvc NetEndpoint as a "Net/1" CapRpc capability.
let ofNetEndpoint (ep: NetEndpoint) : CapRpc.Value =
    ofBackend (epBackend ep)

#endif
