module BlockCache

// One authenticated request and reply channel per client, with one
// outstanding command. Requests carry one whole logical block or a fence.
// The send grant authorizes the session; the data grant authorizes a buffer
// only for that request, with the operation and byte extent checked by the
// provider. No client supplies a reply endpoint or a provider/device index.
[<Struct>]
type BlockGeometry = { BlockBytes: int<bytes>; Blocks: int64; Writable: bool }

[<Struct>]
type BlockClient = private { Request: SendEndpoint; Response: RecvEndpoint }
[<Struct>]
type BlockServer = private { Commands: RecvEndpoint; Results: SendEndpoint; CanWrite: bool }
[<Struct>]
type BlockLink = private { RequestCtl: EndpointCtl; ResponseCtl: EndpointCtl
                           Client: BlockClient; Server: BlockServer }

let blockDisconnected = -8
let blockBusy = -9

let blockLink (writable: bool) =
    let struct (q, qtx, qrx) = endpointCreate 8
    let struct (r, rtx, rrx) = endpointCreate 2
    if q = 0L<endpointctl> || r = 0L<endpointctl> then
        endpointRevoke q |> ignore
        endpointRevoke r |> ignore
        None
    else
        Some { RequestCtl = q; ResponseCtl = r
               Client = { Request = qtx; Response = rrx }
               Server = { Commands = qrx; Results = rtx; CanWrite = writable } }

let blockLinkClient (link: BlockLink) = link.Client

// Composer-only destruction after consumers quiesce (or before publication
// on failed startup). Clients disconnect with blockCloseClient so the
// provider can drain and drop grants for every already-enqueued command.
let blockRevoke (link: BlockLink) =
    endpointRevoke link.RequestCtl |> ignore
    endpointRevoke link.ResponseCtl |> ignore

let blockMoveClient (client: BlockClient) (owner: ProcIdentity) =
    let tx = endpointMoveSend client.Request owner false
    let rx = endpointMoveRecv client.Response owner false
    if tx = 0L<sendendpoint> || rx = 0L<recvendpoint> then None
    else Some { Request = tx; Response = rx }

let private blockMoveServer (link: BlockLink) (owner: ProcIdentity) =
    let rx = endpointMoveRecv link.Server.Commands owner false
    let tx = endpointMoveSend link.Server.Results owner false
    if rx = 0L<recvendpoint> || tx = 0L<sendendpoint> then None
    else Some { Commands = rx; Results = tx; CanWrite = link.Server.CanWrite }

let blockCloseClient (port: BlockClient) =
    endpointCloseSend port.Request |> ignore
    endpointCloseRecv port.Response |> ignore

// Four words enqueue atomically: op (2 bits) and byte offset (29 bits),
// LBA low and high words, and the data grant. No per-command metadata heap
// or separate request allocation. The backing provider validates all fields.
let blockBegin (port: BlockClient) (op: int) (lba: int64) (data: int) (off: int<bytes>) =
    let receiver = endpointReceiverForSend port.Request
    if receiver <= 0 then blockDisconnected
    elif op < BDEV_READ || op > BDEV_FLUSH || off < 0<bytes> || off > 0x1FFFFFFF<bytes> then BDEV_EINVAL
    elif data <> 0 && bufShareTo data receiver <> 1 then BDEV_EINVAL
    else
        let header = (int off <<< 2) ||| op
        match endpointTrySend4To port.Request receiver header (int lba) (int (lba >>> 32)) data with
        | 1 -> 0
        | result ->
            if data <> 0 then bufCancelGrant data receiver
            if result = 0 then blockBusy else blockDisconnected

let blockAwait (port: BlockClient) =
    let reply = sync (endpointRecvEvent port.Response) 0
    if reply = ENDPOINT_CLOSED then blockDisconnected
    elif reply &&& 1 = 0 then reply >>> 1
    else -(reply >>> 1)

let blockCall port op lba data off =
    let st = blockBegin port op lba data off
    if st = 0 then blockAwait port else st

let private blockReply (port: BlockServer) sender status =
    let word = if status < 0 then ((-status) <<< 1) ||| 1 else status <<< 1
    // A dead client or one violating its single-command window cannot block
    // any other session. The command and all grants have been settled first.
    endpointTrySendTo port.Results sender word |> ignore

let private blockRequest (geo: BlockGeometry) (port: BlockServer) (header: int) run =
    // Read the authenticated sender while the three body words still pin
    // the sending identity, even if this client has already exited.
    let sender = endpointSenderForRecv port.Commands
    let struct (received, lo, hi, data) = endpointTryRead3 port.Commands
    if received <> 1 || (data <> 0 && bufTakeFrom data sender <> 1) then blockReply port sender BDEV_EINVAL
    else
        let op = header &&& 3
        let lba = (int64 hi <<< 32) ||| (int64 lo &&& 0xFFFFFFFFL)
        let off = int (uint32 header >>> 2) * 1<bytes>
        let live = procSerialAlive sender = 1
        let st =
            if not live then blockDisconnected
            elif op = BDEV_FLUSH then
                if not (geo.Writable && port.CanWrite) then BDEV_EROFS
                elif lba <> 0L || data <> 0 || off <> 0<bytes> then BDEV_EINVAL
                else run op lba data off
            elif op <> BDEV_READ && op <> BDEV_WRITE then BDEV_EINVAL
            elif op = BDEV_WRITE && not (geo.Writable && port.CanWrite) then BDEV_EROFS
            elif lba < 0L || lba >= geo.Blocks then BDEV_EBOUNDS
            elif data = 0 || off < 0<bytes> || int64 off + int64 geo.BlockBytes > int64 (bufLen data) then BDEV_EINVAL
            else run op lba data off
        if data <> 0 then bufRelease data
        if live then blockReply port sender st

let private nativeServe (port: BlockServer, backing: BdevPartition) =
    bufCapStrict ()
    let geo = { BlockBytes = bdevPartitionBlockBytes backing; Blocks = bdevPartitionBlocks backing
                Writable = bdevPartitionWritable backing }
    let reply = ringCreate 2
    if reply <> 0 then
        let recv = endpointRecvEvent port.Commands
        let run op lba data off = bdevPartitionIo backing reply op lba (if op = BDEV_FLUSH then 0 else 1) data off
        let mutable active = true
        while active do
            let req = sync recv 0
            if req = ENDPOINT_CLOSED then active <- false
            else blockRequest geo port req run
        ringFree reply

// Composer creates the native partition provider and moves the client grant
// into its consumer with blockMoveClient. No legacy bdev handle is exposed.
let blockStartNative (backing: BdevPartition) (link: BlockLink) =
    spawnWithEndpointWiring "native-block" 0 (heapSize 0L<bytes>) 0L<bytes>
        (fun owner ->
            match blockMoveServer link owner with
            | None -> None
            | Some port -> Some (port, backing)) nativeServe

// Cache state belongs to the cache process. Cache data is one out-of-heap
// buffer, with a bounded private table of one-sector lines. Dirty lines are
// never replaced until both all writes and their backing fence succeed.
type private CacheState =
    { Geometry: BlockGeometry; Backing: BlockClient; Data: int
      Lba: int64[]; Dirty: bool[]; mutable Next: int }

let private cacheOffset (state: CacheState) line = line * state.Geometry.BlockBytes

let private cacheDrain (state: CacheState) explicitFence =
    let mutable i = 0
    let mutable st = 0
    let mutable wrote = false
    while i < state.Lba.Length && st = 0 do
        if state.Dirty.[i] then
            st <- blockCall state.Backing BDEV_WRITE state.Lba.[i] state.Data (cacheOffset state i)
            wrote <- true
        i <- i + 1
    if st = 0 && (wrote || explicitFence) then
        st <- blockCall state.Backing BDEV_FLUSH 0L 0 0<bytes>
        if st = 0 && wrote then
            for line in 0 .. state.Dirty.Length - 1 do state.Dirty.[line] <- false
    st

let private cacheFind (state: CacheState) lba =
    let mutable i = 0
    while i < state.Lba.Length && state.Lba.[i] <> lba do i <- i + 1
    if i = state.Lba.Length then -1 else i

let private cacheVictim (state: CacheState) =
    let n = state.Lba.Length
    let mutable i = 0
    let mutable victim = -1
    while i < n && victim < 0 do
        let line = (state.Next + i) % n
        if not state.Dirty.[line] then victim <- line
        i <- i + 1
    if victim >= 0 then struct (victim, 0)
    else
        // Serialize this implicit writeback with all client commands, just
        // like explicit FLUSH. On failure the resident data remains dirty.
        struct (state.Next, cacheDrain state false)

let private cacheRun (state: CacheState) op lba data off =
    if op = BDEV_FLUSH then cacheDrain state true
    else
        let hit = cacheFind state lba
        let struct (line, evictionStatus) = if hit >= 0 then struct (hit, 0) else cacheVictim state
        if evictionStatus <> 0 then evictionStatus
        else
            let at = cacheOffset state line
            let n = int state.Geometry.BlockBytes
            if op = BDEV_WRITE then
                if bufCopy state.Data (int at) data (int off) n <> n then BDEV_EINVAL
                else
                    state.Lba.[line] <- lba
                    state.Dirty.[line] <- true
                    if hit < 0 then state.Next <- (line + 1) % state.Lba.Length
                    0
            else
                let st =
                    if hit >= 0 then 0
                    else
                        // Failed reads may have modified the DMA destination.
                        // Do not expose the old tag or publish a new tag yet.
                        state.Lba.[line] <- -1L
                        let result = blockCall state.Backing BDEV_READ lba state.Data at
                        if result = 0 then
                            state.Lba.[line] <- lba
                            state.Next <- (line + 1) % state.Lba.Length
                        result
                if st <> 0 then st
                elif bufCopy data (int off) state.Data (int at) n = n then 0
                else BDEV_EINVAL

type private CacheSession =
    { Port: BlockServer; mutable Event: Event; mutable Pending: int }

let private cacheServe (ports: BlockServer[], geo: BlockGeometry, lines: int, backing: BlockClient) =
    bufCapStrict ()
    let data = bufAlloc (int (lines * geo.BlockBytes))
    if data <> 0 then
        let state = { Geometry = geo; Backing = backing; Data = data; Lba = Array.create lines -1L
                      Dirty = Array.zeroCreate lines; Next = 0 }
        let sessions = Array.init ports.Length (fun i ->
            let s = { Port = ports.[i]; Event = Never; Pending = -1 }
            s.Event <- Wrap (endpointRecvEvent s.Port.Commands, fun cmd -> s.Pending <- cmd; i)
            s)
        let run = cacheRun state
        let mutable count = sessions.Length
        let mutable first = 0
        while count > 0 do
            let mutable select = -1
            let mutable i = 0
            while i < sessions.Length && select = -1 do
                let slot = (first + i) % sessions.Length
                let s = sessions.[slot]
                if s.Pending = -1 then
                    let cmd = endpointTryRecv s.Port.Commands
                    if cmd <> -1 then
                        s.Pending <- cmd
                        select <- slot
                i <- i + 1
            if select = -1 then
                let mutable evt = Never
                for i in sessions.Length - 1 .. -1 .. 0 do
                    if sessions.[i].Pending <> ENDPOINT_CLOSED then evt <- Choose (sessions.[i].Event, evt)
                select <- sync evt 0
            let s = sessions.[select]
            if s.Pending = ENDPOINT_CLOSED then count <- count - 1
            else
                blockRequest geo s.Port s.Pending run
                s.Pending <- -1
            first <- (select + 1) % sessions.Length
        // No clients can retry now. Only successful fences promise durability;
        // do not leave deferred I/O or any buffer alive after this instance.
        if cacheDrain state false <> 0 then putS "[BLOCK-CACHE] discarded unfenced data on disconnect\n"
        bufRelease data
    blockCloseClient backing

// Front ports are independent single-flight connections. The process can
// be started more than once with distinct backing and front grants. Revoke
// composed links on startup failure and after their consumers have stopped.
let blockStartCache (geo: BlockGeometry) (lines: int) (links: BlockLink[]) (backing: BlockClient) =
    if lines <= 0 || lines > 64 || links.Length = 0 || links.Length > 8 ||
       geo.BlockBytes <= 0<bytes> || geo.BlockBytes > pageBytes || geo.Blocks <= 0L then 0L<procidentity>
    else
        spawnWithEndpointWiring "block-cache" 0 (heapSize 0L<bytes>) 0L<bytes>
            (fun owner ->
                let ports = Array.zeroCreate<BlockServer> links.Length
                let mutable ok = true
                let mutable i = 0
                while i < links.Length && ok do
                    match blockMoveServer links.[i] owner with
                    | None -> ok <- false
                    | Some port -> ports.[i] <- port
                    i <- i + 1
                if not ok then None
                else
                    match blockMoveClient backing owner with
                    | None -> None
                    | Some provider -> Some (ports, geo, lines, provider)) cacheServe
