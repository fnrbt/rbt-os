/// One fixed-size BlockLease session served over ScopedBlock/1. The connection
/// carries read, write and flush only; no pool, owner or resize authority.
///
/// Each side is strictly one request, one reply. A malformed message, a peer
/// mismatch or a lost reply retires the connection. Each block crosses in its
/// own exact 4096-byte buffer, which is never written again once sent. A
/// well-formed Write whose buffer is not one readable block only fails itself.
module BlockProvider

let role: Environment.Role = { Id = 18; Version = 1; Rights = 7 }
let readOnlyRole: Environment.Role = { Id = 18; Version = 1; Rights = 1 }

[<Literal>]
let private StatusRevoked = -1
[<Literal>]
let private StatusReadOnly = -2
[<Literal>]
let private StatusBounds = -3
[<Literal>]
let private StatusInvalid = -4
[<Literal>]
let private StatusIo = -5

[<Literal>]
let private LaneWords = 32
[<Literal>]
let private TimeoutMs = 10000
[<Literal>]
let private MaxScratchBlocks = 16384
// format: two superblocks and two tables of at most 17 blocks each.
[<Literal>]
let private ScratchOverhead = 36

let private validSlice (bytes: byte[]) off =
    off >= 0 && off <= bytes.Length - BlockLease.BlockSize

// The caller owns the returned reference until it discards the frame.
let private snapshot (src: byte[]) off : Wire.SharedBuffer option =
    let h = bufAlloc BlockLease.BlockSize
    if h <= 0 then None
    else
        let p = bufAddrK (bufH h)
        if kIsNull p then
            bufRelease h
            None
        else
            kCopyArrayBytes p src off BlockLease.BlockSize
            Some (WireIpc.share h)

// Borrows the buffer. False means it is not exactly one readable block.
let private copyOut (data: Wire.SharedBuffer) (dst: byte[]) off =
    let h = WireIpc.handle data
    if bufLen h <> BlockLease.BlockSize then false
    else
        let p = bufAddrK (bufH h)
        if kIsNull p then false
        else
            for i = 0 to BlockLease.BlockSize - 1 do
                dst.[off + i] <- byte (kRd8 p (i * 1<bytes>))
            true

// ---------------------------------------------------------------------------
// Server
// ---------------------------------------------------------------------------

type Server = private {
    Session: BlockLease.SessionGrant
    Blocks: int
    Writable: bool
    Page: byte[]
    Role: Environment.Role
    Client: Wire.Channel<unit>
    Commands: RecvEndpoint
    Replies: SendEndpoint
    CommandCtl: EndpointCtl
    ReplyCtl: EndpointCtl
    mutable Closed: bool
}

/// Idempotent. Revokes both lanes, wherever the client pair now lives.
let close (s: Server) : unit =
    if not s.Closed then
        s.Closed <- true
        endpointRevoke s.CommandCtl |> ignore
        endpointRevoke s.ReplyCtl |> ignore

let private openServer (session: BlockLease.SessionGrant) writable : Server option =
    match BlockLease.capacity session with
    | BlockLease.Ok blocks when blocks > 0 ->
        let struct (commandCtl, request, commands) = endpointCreate LaneWords
        let struct (replyCtl, replies, reply) = endpointCreate LaneWords
        if commandCtl = 0L<endpointctl> || replyCtl = 0L<endpointctl> then
            endpointRevoke commandCtl |> ignore
            endpointRevoke replyCtl |> ignore
            None
        else
            Some { Session = session; Blocks = blocks; Writable = writable
                   Page = Array.zeroCreate<byte> BlockLease.BlockSize
                   Role = (if writable then role else readOnlyRole)
                   Client = WireIpc.pair<unit> request reply
                   Commands = commands; Replies = replies
                   CommandCtl = commandCtl; ReplyCtl = replyCtl; Closed = false }
    | _ -> None

/// None unless the session is live and writable.
let openPort (session: BlockLease.SessionGrant) : Server option =
    if BlockLease.sessionWritable session then openServer session true else None

/// The server itself refuses Write and Flush, even if the session allows them.
let openReadOnly (session: BlockLease.SessionGrant) : Server option =
    openServer session false

let port (s: Server) : Launch.Port =
    { Role = s.Role; Channel = s.Client; Withdraw = fun () -> close s }

// Carries the new server out of the mint callback.
type private Minted = { mutable Opened: Server option }

/// Mint a separate read-only connection to the source's session, in a new root
/// under `root`. That root must hold the source's port and not have sent it.
/// Refused unless the source is open, live, writable and still its original
/// size. The caller serves the returned server. On None nothing new is left
/// open and the source is untouched.
let reexportReadOnly (root: Launch.Root) (budget: Launch.Budget) (source: Server) : (Launch.Root * Server) option =
    if source.Closed || not source.Writable || not (BlockLease.sessionWritable source.Session) then None
    else
        let minted: Minted = { Opened = None }
        let mint () : Launch.Port option =
            match openReadOnly source.Session with
            | None -> None
            | Some server ->
                if server.Blocks = source.Blocks then
                    minted.Opened <- Some server
                    Some (port server)
                else
                    close server
                    None
        let derived: Launch.Root option = Launch.derivePort root budget (port source) readOnlyRole mint
        match derived with
        | Some child ->
            match minted.Opened with
            | Some server -> Some (child, server)
            | None ->
                Launch.revoke child
                None
        | None ->
            // Launch does not withdraw a port that it refuses as an alias.
            match minted.Opened with
            | Some server -> close server
            | None -> ()
            None

let private statusOf (error: BlockLease.BlockError) =
    match error with
    | BlockLease.Revoked -> StatusRevoked
    | BlockLease.ReadOnly -> StatusReadOnly
    | BlockLease.OutOfBounds -> StatusBounds
    | BlockLease.InvalidArg -> StatusInvalid
    | _ -> StatusIo

// 0 when the operation may proceed. The size is fixed when the port opens, so
// a volume that grows later does not widen it.
let private refusal (s: Server) index mutates =
    if not (BlockLease.sessionLive s.Session) then StatusRevoked
    elif mutates && not s.Writable then StatusReadOnly
    elif index < 0 || index >= s.Blocks then StatusBounds
    else 0

// Backend I/O may wait, so check again that the session was not revoked.
let private completed (s: Server) (result: BlockLease.BlockResult<unit>) : ScopedBlock.Response =
    match result with
    | BlockLease.Err e -> ScopedBlock.Failed (statusOf e)
    | BlockLease.Ok () ->
        if BlockLease.sessionLive s.Session then ScopedBlock.Done
        else ScopedBlock.Failed StatusRevoked

// None is a protocol violation.
let private answer (s: Server) (request: ScopedBlock.Request) : ScopedBlock.Response option =
    match request with
    | ScopedBlock.Capacity ->
        match BlockLease.capacity s.Session with
        | BlockLease.Err e -> Some (ScopedBlock.Failed (statusOf e))
        | BlockLease.Ok blocks when blocks >= s.Blocks -> Some (ScopedBlock.Size s.Blocks)
        | BlockLease.Ok _ -> Some (ScopedBlock.Failed StatusRevoked)
    | ScopedBlock.Read index ->
        let status = refusal s index false
        if status <> 0 then Some (ScopedBlock.Failed status)
        else
            match completed s (BlockLease.readBlock s.Session index s.Page 0) with
            | ScopedBlock.Done ->
                match snapshot s.Page 0 with
                | Some data -> Some (ScopedBlock.Data data)
                | None -> Some (ScopedBlock.Failed StatusIo)
            | failed -> Some failed
    | ScopedBlock.Write (index, data) ->
        // Copy first: the sender still holds a reference to this buffer.
        // A bad attachment is refused before any block is touched.
        if not (copyOut data s.Page 0) then Some (ScopedBlock.Failed StatusInvalid)
        else
            let status = refusal s index true
            if status <> 0 then Some (ScopedBlock.Failed status)
            else Some (completed s (BlockLease.writeBlock s.Session index s.Page 0))
    | ScopedBlock.Flush ->
        let status = refusal s 0 true
        if status <> 0 then Some (ScopedBlock.Failed status)
        else Some (completed s (BlockLease.flush s.Session))

let private serve (s: Server) (length: int) : unit =
    if not s.Closed then
        let peer = endpointSenderForRecv s.Commands
        // Both lanes must belong to the same process.
        if length <= 0 || peer <= 0 || endpointReceiverForSend s.Replies <> peer then close s
        else
            match WireIpc.receive s.Commands length with
            | None -> close s
            | Some frame ->
                let response =
                    match ScopedBlock.RequestCodec.tryDecode frame with
                    | Some request -> answer s request
                    | None -> None
                WireIpc.discard frame
                match response with
                | None -> close s
                | Some value ->
                    let reply = ScopedBlock.ResponseCodec.encode value
                    let sent = WireIpc.trySend s.Replies peer reply
                    WireIpc.discard reply
                    if not sent then close s

/// The request lane and its handler, for an owner with its own event loop.
/// Stop waiting on the lane once the handler has closed the server.
let wake (s: Server) : Event * (int -> unit) =
    (endpointRecvEvent s.Commands, serve s)

/// Each wake handles one request. The event yields 1 once the server closes.
let addRequests (s: Server) (events: ResizeArray<Event>) : unit =
    if not s.Closed then
        events.Add(Wrap(endpointRecvEvent s.Commands, fun length ->
            serve s length
            if s.Closed then 1 else 0))

// ---------------------------------------------------------------------------
// Local sessions
// ---------------------------------------------------------------------------

let private succeeded (result: BlockLease.BlockResult<unit>) =
    match result with
    | BlockLease.Ok () -> true
    | BlockLease.Err _ -> false

/// Use a session on its own heap, without a connection. The size is fixed now.
let ofSession (session: BlockLease.SessionGrant) : BlockLease.BlockBackend option =
    match BlockLease.capacity session with
    | BlockLease.Ok blocks when blocks > 0 ->
        let total = int64 blocks
        Some { TotalBlocks = total
               ReadBlock = fun index dst off ->
                   index >= 0L && index < total
                   && succeeded (BlockLease.readBlock session (int index) dst off)
               WriteBlock = fun index src off ->
                   index >= 0L && index < total
                   && succeeded (BlockLease.writeBlock session (int index) src off)
               Flush = fun () -> succeeded (BlockLease.flush session) }
    | _ -> None

// Volume slots in a guest's pool, including the catalog's own.
[<Literal>]
let private GuestVolumes = 8
[<Literal>]
let private MinGuestBlocks = 16L
// The dedicated PIC notes volume. Not an alias of pkg-notes/default.
[<Literal>]
let private NotesVolume = "rbt-init/default"
// Both the size and the quota, so no session on it can grow.
[<Literal>]
let private NotesBlocks = 1

/// ERASES the volume and writes a catalog for `mount` that holds only the notes
/// volume. Only the trusted machine composer may call this, and only on a
/// freshly provisioned, writable, private guest volume. After false the volume
/// must not be used.
let initialize (session: BlockLease.SessionGrant) : bool =
    if not (BlockLease.sessionWritable session) then false
    else
        match ofSession session with
        | Some backend when backend.TotalBlocks >= MinGuestBlocks ->
            match BlockPool.formatAndOpen backend GuestVolumes with
            | BlockPool.Ok catalog ->
                match BlockPool.provisionVolume catalog NotesVolume NotesBlocks NotesBlocks with
                | BlockPool.Ok _ -> true
                | BlockPool.Err _ -> false
            | BlockPool.Err _ -> false
        | _ -> false

/// A writable session on the one-block notes volume made by `initialize`. Never
/// formats or creates: a missing or wrongly sized volume gives None. The result
/// keeps its own catalog mount, so the caller must not mount this volume again,
/// here or through a port, until it has finished with the result.
let notes (session: BlockLease.SessionGrant) : BlockLease.SessionGrant option =
    if not (BlockLease.sessionWritable session) then None
    else
        match ofSession session with
        | None -> None
        | Some backend ->
            match BlockPool.mountExclusive backend backend.TotalBlocks GuestVolumes with
            | BlockPool.Err _ -> None
            | BlockPool.Ok catalog ->
                match BlockPool.openOwner catalog NotesVolume with
                | BlockPool.Err _ -> None
                | BlockPool.Ok owner ->
                    match BlockLease.maxBlocks owner with
                    | BlockLease.Ok quota when quota = NotesBlocks ->
                        match BlockLease.delegateSession owner true with
                        | BlockLease.Err _ -> None
                        | BlockLease.Ok granted ->
                            match BlockLease.capacity granted with
                            | BlockLease.Ok blocks when blocks = NotesBlocks -> Some granted
                            | _ -> None
                    | _ -> None

/// A writable RAM volume of exactly this many blocks. Nothing reaches a disk.
let scratch (blocks: int) : BlockLease.SessionGrant option =
    if blocks < 1 || blocks > MaxScratchBlocks then None
    else
        match BlockLease.format (BlockLease.createRamBackend (blocks + ScratchOverhead)) 1 with
        | BlockLease.Err _ -> None
        | BlockLease.Ok pool ->
            match BlockLease.createVolume pool blocks blocks with
            | BlockLease.Err _ -> None
            | BlockLease.Ok owner ->
                match BlockLease.delegateSession owner true with
                | BlockLease.Ok session -> Some session
                | BlockLease.Err _ -> None

// ---------------------------------------------------------------------------
// Client
// ---------------------------------------------------------------------------

type private Client = {
    Transport: Wire.Transport
    Send: SendEndpoint
    Receive: RecvEndpoint
    Size: int
    CanWrite: bool
    mutable Busy: bool
    mutable Live: bool
}

let private retire (c: Client) =
    c.Live <- false
    endpointCloseSend c.Send |> ignore
    endpointCloseRecv c.Receive |> ignore

let private connected (c: Client) =
    c.Live && endpointReceiverForSend c.Send > 0 && endpointSenderForRecv c.Receive > 0

let private sameRole (a: Environment.Role) (b: Environment.Role) =
    a.Id = b.Id && a.Version = b.Version && a.Rights = b.Rights

// None is an unknown status, hence a protocol violation.
let private errorOf status : BlockClient.BlockError option =
    match status with
    | StatusRevoked -> Some BlockClient.Revoked
    | StatusReadOnly -> Some BlockClient.Denied
    | StatusBounds -> Some BlockClient.OutOfBounds
    | StatusInvalid -> Some BlockClient.InvalidArg
    | StatusIo -> Some BlockClient.IoError
    | _ -> None

// Consumes the request. accept borrows the reply and returns None for one it
// did not expect. None overall means the connection cannot be used again.
let private exchange (transport: Wire.Transport) (request: ScopedBlock.Request)
                     (accept: ScopedBlock.Response -> int option) : Result<int, BlockClient.BlockError> option =
    let frame = ScopedBlock.RequestCodec.encode request
    let reply = transport.Request frame
    transport.Discard frame
    match reply with
    | None -> None
    | Some answered ->
        let result =
            match ScopedBlock.ResponseCodec.tryDecode answered with
            | None -> None
            | Some (ScopedBlock.Failed status) ->
                match errorOf status with
                | Some e -> Some (Error e)
                | None -> None
            | Some response ->
                match accept response with
                | Some value -> Some (Ok value)
                | None -> None
        transport.Discard answered
        result

let private acceptSize (response: ScopedBlock.Response) =
    match response with
    | ScopedBlock.Size blocks when blocks > 0 -> Some blocks
    | _ -> None

let private acceptDone (response: ScopedBlock.Response) =
    match response with
    | ScopedBlock.Done -> Some 0
    | _ -> None

// The caller has checked `idle`, so nothing else is in flight.
let private call (c: Client) request accept : Result<unit, BlockClient.BlockError> =
    c.Busy <- true
    let result = exchange c.Transport request accept
    c.Busy <- false
    match result with
    | Some (Ok _) -> Ok ()
    | Some (Error BlockClient.Revoked) ->
        retire c
        Error BlockClient.Revoked
    | Some (Error e) -> Error e
    | None ->
        retire c
        Error BlockClient.IoError

// Why a request may not be sent now. An overlapping call from another task
// fails by itself, without disturbing the one in flight.
let private idle (c: Client) : BlockClient.BlockError option =
    if not c.Live then Some BlockClient.Revoked
    elif c.Busy then Some BlockClient.IoError
    else None

let private blocked (c: Client) (index: int64) (bytes: byte[]) off : BlockClient.BlockError option =
    if index < 0L || index >= int64 c.Size then Some BlockClient.OutOfBounds
    elif not (validSlice bytes off) then Some BlockClient.InvalidArg
    else idle c

let private readAt (c: Client) (index: int64) (dst: byte[]) off : Result<unit, BlockClient.BlockError> =
    match blocked c index dst off with
    | Some e -> Error e
    | None ->
        call c (ScopedBlock.Read (int index)) (fun response ->
            match response with
            | ScopedBlock.Data data when copyOut data dst off -> Some 0
            | _ -> None)

let private writeAt (c: Client) (index: int64) (src: byte[]) off : Result<unit, BlockClient.BlockError> =
    if not c.CanWrite then Error BlockClient.Denied
    else
        match blocked c index src off with
        | Some e -> Error e
        | None ->
            match snapshot src off with
            | None -> Error BlockClient.IoError
            | Some data -> call c (ScopedBlock.Write (int index, data)) acceptDone

let private flushAll (c: Client) : Result<unit, BlockClient.BlockError> =
    if not c.CanWrite then Error BlockClient.Denied
    else
        match idle c with
        | Some e -> Error e
        | None -> call c ScopedBlock.Flush acceptDone

// On None the caller still owns the channel.
let private openClient (requested: Environment.Role) (channel: Wire.Channel<unit>) : Client option =
    let writable = sameRole requested role
    let struct (tx, rx) = WireIpc.endpoints channel
    if not (writable || sameRole requested readOnlyRole)
       || tx = 0L<sendendpoint> || rx = 0L<recvendpoint> then None
    else
        let transport = WireIpc.transport tx rx TimeoutMs
        match exchange transport ScopedBlock.Capacity acceptSize with
        | Some (Ok blocks) ->
            Some { Transport = transport; Send = tx; Receive = rx; Size = blocks
                   CanWrite = writable; Busy = false; Live = true }
        | _ -> None

let private isOk (result: Result<unit, BlockClient.BlockError>) =
    match result with
    | Ok () -> true
    | Error _ -> false

let private backendOf (c: Client) : BlockLease.BlockBackend =
    { TotalBlocks = int64 c.Size
      ReadBlock = fun index dst off -> isOk (readAt c index dst off)
      WriteBlock = fun index src off -> isOk (writeAt c index src off)
      Flush = fun () -> isOk (flushAll c) }

/// The requested role must match exactly, including version and rights. Use
/// only one client per channel. On None the caller still owns the channel.
let connect (requested: Environment.Role) (channel: Wire.Channel<unit>) : BlockLease.BlockBackend option =
    match openClient requested channel with
    | Some c -> Some (backendOf c)
    | None -> None

/// Like connect, but with precise errors. Buffers must be exactly one block.
let device (requested: Environment.Role) (channel: Wire.Channel<unit>) : BlockClient.Device option =
    match openClient requested channel with
    | None -> None
    | Some c ->
        let whole (bytes: byte[]) = bytes.Length = BlockLease.BlockSize
        Some { Capacity = int64 c.Size; BlockSize = BlockLease.BlockSize; Writable = c.CanWrite
               IsLive = fun () -> connected c
               Read = fun index dst ->
                   if whole dst then readAt c index dst 0 else Error BlockClient.InvalidArg
               Write = fun index src ->
                   if whole src then writeAt c index src 0 else Error BlockClient.InvalidArg
               Flush = fun () -> flushAll c }

/// Connect and mount the catalog written by `initialize`. Never formats: a blank
/// or damaged volume gives None. The caller keeps the channel, but a failed
/// exchange may already have closed it. Use only one client per channel.
let mount (requested: Environment.Role) (channel: Wire.Channel<unit>) : BlockPool.Catalog option =
    match connect requested channel with
    | None -> None
    | Some backend ->
        match BlockPool.mountExclusive backend backend.TotalBlocks GuestVolumes with
        | BlockPool.Ok catalog -> Some catalog
        | BlockPool.Err _ -> None

/// True when the catalog mounts. Never writes. The caller keeps the channel, as
/// for `mount`.
let inspect (requested: Environment.Role) (channel: Wire.Channel<unit>) : bool =
    match mount requested channel with
    | Some _ -> true
    | None -> false

/// Publish a backend while the role is bound. Runs on the client's own heap.
let binding (requested: Environment.Role) (optional: bool)
            (publish: BlockLease.BlockBackend option -> unit) : GuestInit.Binding =
    { Need = { Role = requested; Optional = optional }
      Bind = fun channel ->
          match openClient requested channel with
          | None -> None
          | Some c ->
              publish (Some (backendOf c))
              Some (fun () ->
                  // A failing subscriber must not keep the connection open.
                  try publish None with _ -> ()
                  retire c) }
