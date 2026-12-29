module ProfileServices

// ============================================================================
// ProfileStore/1 — Virtualized per-profile storage capability.
//
// From an app's perspective this is simply an ordinary OS service endpoint
// (raw 4 KiB BlockLease or scoped VfsScope project files). The app
// never sees AppManager/1 or knows whether backing storage is durable or
// ephemeral RAM.
//
// Cross-process boundary: only SendEndpoint/RecvEndpoint handles cross
// spawnWithWiring; BlockLease.SessionGrant and VfsScope.Grant stay strictly
// inside the provider process.
// ============================================================================

open Units
open Base
open Ipc
open Proc

[<Literal>]
let private opGetInfo = 1
[<Literal>]
let private opReadBlock = 2
[<Literal>]
let private opFlush = 3
[<Literal>]
let private opReadProject = 4
[<Literal>]
let private opBuildProject = 5
[<Literal>]
let private opBegin = 6
[<Literal>]
let private opEnd = 7
[<Literal>]
let private blockWrite = 0x424C57
[<Literal>]
let private blockData = 0x424C44
[<Literal>]
let private blockOk = 0x424C4F
[<Literal>]
let private blockError = 0x424C45
[<Literal>]
let private projectWrite = 0x505257
[<Literal>]
let private projectData = 0x505244
[<Literal>]
let private projectMissing = 0x50524D
[<Literal>]
let private recSize = 8

type Client =
    { Provider: ProcIdentity
      Req: SendEndpoint
      Resp: RecvEndpoint }

// The project is selected by the provider, never by a client-supplied path.
type Project =
    | FSharp
    | PodmanC of (unit -> Result<string,string>)

type Lane =
    { ProfileId: string
      Gen: int
      Blocks: BlockLease.SessionGrant option
      Dir: VfsScope.Grant option
      Project: Project option
      Req: RecvEndpoint
      Resp: SendEndpoint
      mutable Active: bool
      mutable Closed: bool }

type Server =
    { Provider: ProcIdentity
      Lanes: ResizeArray<Lane>
      ReadBuffer: byte[] }

let emptyClient : Client =
    { Provider = 0L<procidentity>
      Req = 0L<sendendpoint>
      Resp = 0L<recvendpoint> }

let clientAvailable (c: Client) : bool =
    int64 c.Provider <> 0L && int64 c.Req <> 0L && int64 c.Resp <> 0L

let closeClient (c: Client) =
    if int64 c.Req <> 0L then endpointCloseSend c.Req |> ignore
    if int64 c.Resp <> 0L then endpointCloseRecv c.Resp |> ignore

let moveClient (c: Client) (dest: ProcIdentity) : Client =
    if not (clientAvailable c) then emptyClient
    else
        let req = endpointMoveSend c.Req dest false
        let resp = endpointMoveRecv c.Resp dest false
        if int64 req <> 0L && int64 resp <> 0L then
            { Provider = c.Provider; Req = req; Resp = resp }
        else
            closeClient c
            emptyClient

let closeLane (l: Lane) =
    if not l.Closed then
        l.Closed <- true
        l.Active <- false
        if int64 l.Req <> 0L then endpointCloseRecv l.Req |> ignore
        if int64 l.Resp <> 0L then endpointCloseSend l.Resp |> ignore

let laneValid (l: Lane) : bool =
    not l.Closed && int64 l.Req <> 0L && int64 l.Resp <> 0L

let createServer (provider: ProcIdentity) : Server =
    { Provider = provider
      Lanes = ResizeArray<Lane>()
      ReadBuffer = Array.zeroCreate<byte> BlockLease.BlockSize }

let mintClient (srv: Server) (profileId: string) (gen: int) (blocksOpt: BlockLease.SessionGrant option) (dirOpt: VfsScope.Grant option) project : Client =
    let struct (reqCtl, reqTx, reqRx) = endpointCreate 16
    let struct (respCtl, respTx, respRx) = endpointCreate 16
    if int64 reqTx = 0L || int64 respTx = 0L then
        if int64 reqCtl <> 0L then endpointRevoke reqCtl |> ignore
        if int64 respCtl <> 0L then endpointRevoke respCtl |> ignore
        emptyClient
    else
        let lane =
            { ProfileId = profileId
              Gen = gen
              Blocks = blocksOpt
              Dir = dirOpt
              Project = project
              Req = reqRx
              Resp = respTx
              Active = false
              Closed = false }
        srv.Lanes.Add lane
        { Provider = srv.Provider; Req = reqTx; Resp = respRx }

let revokeForProfile (srv: Server) (profileId: string) =
    for i = 0 to srv.Lanes.Count - 1 do
        if srv.Lanes.[i].ProfileId = profileId then
            closeLane srv.Lanes.[i]

let closeAll (srv: Server) =
    for i = 0 to srv.Lanes.Count - 1 do
        closeLane srv.Lanes.[i]

let private sendOp (c: Client) (op: int) (arg: int) : int =
    if not (clientAvailable c) then 0
    else
        let receiver = endpointReceiverForSend c.Req
        let m = msgAlloc recSize
        if receiver <= 0 || m <= 0 then
            if m > 0 then msgRelease m
            0
        else
            let p = msgPayloadK m
            kWr32 p 0<bytes> op
            kWr32 p 4<bytes> arg
            let sent = endpointTrySendRecordTo c.Req receiver p (recSize * 1<bytes>)
            msgRelease m
            if sent <> 1 then 0
            else
                // Build has its own bounded VM startup and transfer deadlines.
                // Do not leave a late build reply queued for the next file read.
                let limit = if op = opBuildProject then deadlineNever else deadlineInMs 2000L<ms>
                syncUntil (endpointRecvEvent c.Resp) limit

/// Returns struct (gen, blocks).
let getInfo (c: Client) : struct (int * int) =
    let reply = sendOp c opGetInfo 0
    if reply <= 0 || reply = ENDPOINT_CLOSED then struct (0, 0)
    else struct ((reply >>> 16) &&& 0xFFFF, reply &&& 0xFFFF)

// Only one outstanding request per lane. Retire it on a timeout or malformed
// reply so a late acknowledgment cannot be taken for a later operation.
let private acknowledged c reply =
    if reply = blockOk then true
    else
        if reply <> blockError then closeClient c
        false

let beginBlocks c = acknowledged c (sendOp c opBegin 0)
let endBlocks c = acknowledged c (sendOp c opEnd 0)
let flush c = acknowledged c (sendOp c opFlush 0)

let private receiveBlock rx =
    let struct (ok, index, handle, extra) = endpointTryRead3 rx
    let fb = if ok = 1 then bufFrozenReceive rx handle else noFrozenBuf
    if fb <> noFrozenBuf && extra = 0 && bufFrozenLength fb = BlockLease.BlockSize then
        struct (index, fb)
    else
        bufFrozenRelease fb
        struct (-1, noFrozenBuf)

let readBlock c index (dst: KPtr) =
    let reply = sendOp c opReadBlock index
    if reply = blockData then
        let struct (returned, fb) = receiveBlock c.Resp
        let copied =
            fb <> noFrozenBuf && returned = index &&
            bufFrozenCopyOut fb 0<bytes> dst (BlockLease.BlockSize * 1<bytes>)
        bufFrozenRelease fb
        if not copied then closeClient c
        copied
    else
        if reply <> blockError then closeClient c
        false

let writeBlock (c: Client) index (src: KPtr) =
    let size = BlockLease.BlockSize * 1<bytes>
    let h = bufAllocPrivate size
    if h = 0 then false
    else
        let dst = bufAtPtr h 0 BlockLease.BlockSize
        if kIsNull dst then
            bufRelease h
            false
        else
            kCopy dst src size
            bufSetLen h BlockLease.BlockSize
            let fb = bufFreeze h
            if fb = noFrozenBuf then
                bufRelease h
                false
            else
                let sent = bufFrozenSend4 c.Req blockWrite index fb 0
                bufFrozenRelease fb
                sent && acknowledged c (syncUntil (endpointRecvEvent c.Resp) (deadlineInMs 2000L<ms>))

// A project grant only names these two files. In particular, no filename
// supplied by a compiler or application reaches the provider.
let private projectName project artifact =
    match project with
    | FSharp -> if artifact then "Main.rbo" else "Main.fs"
    | PodmanC _ -> if artifact then "app.elf" else "main.c"

let private projectLimit artifact = if artifact then 16 * 1024 * 1024 else 256 * 1024

let private receiveProject rx =
    let struct (ok, kind, handle, _) = endpointTryRead3 rx
    let fb = if ok = 1 then bufFrozenReceive rx handle else noFrozenBuf
    let artifact = kind = 1
    let bytes =
        if fb <> noFrozenBuf && (kind = 0 || artifact) && bufFrozenLength fb <= projectLimit artifact then
            CapRpc.frozenToBytes fb
        else None
    bufFrozenRelease fb
    struct (artifact, bytes)

let private sendProject tx tag artifact (data: byte[]) =
    if data.Length > projectLimit artifact then false
    else
        let fb = CapRpc.freezeBytes data
        let sent = fb <> noFrozenBuf && bufFrozenSend4 tx tag (if artifact then 1 else 0) fb 0
        bufFrozenRelease fb
        sent

let readProject c artifact =
    let tag = sendOp c opReadProject (if artifact then 1 else 0)
    if tag = projectMissing then Ok None
    elif tag = projectData then
        match receiveProject c.Resp with
        | struct (kind, Some data) when kind = artifact -> Ok (Some data)
        | _ -> Error "Invalid project grant"
    else Error "Workspace unavailable"

let buildProject c =
    if sendOp c opBuildProject 0 <> projectData then Error "Build service unavailable"
    else
        match receiveProject c.Resp with
        | struct (ok, Some data) -> Ok (ok, data)
        | _ -> Error "Invalid build reply"

let writeProject (c: Client) artifact data =
    clientAvailable c && sendProject c.Req projectWrite artifact data &&
    syncUntil (endpointRecvEvent c.Resp) (deadlineInMs 2000L<ms>) = 1

let private asciiBytes (s: string) : byte[] =
    let out = Array.zeroCreate<byte> s.Length
    for i = 0 to s.Length - 1 do
        out.[i] <- byte (int s.[i])
    out

let private blockReply (lane: Lane) sender ok =
    if endpointTrySendTo lane.Resp sender (if ok then blockOk else blockError) <> 1 then
        closeLane lane

let private blockSucceeded result =
    match result with
    | BlockLease.Ok () -> true
    | BlockLease.Err _ -> false

let private sendBlock (lane: Lane) grant index buffer =
    match BlockLease.readBlock grant index buffer 0 with
    | BlockLease.Err _ -> false
    | BlockLease.Ok () ->
        let fb = CapRpc.freezeBytes buffer
        let sent = fb <> noFrozenBuf && bufFrozenSend4 lane.Resp blockData index fb 0
        bufFrozenRelease fb
        sent

let private serveLane (lane: Lane) (scratch: KPtr) buffer (len: int) =
    if len = ENDPOINT_CLOSED then
        closeLane lane
    elif len = blockWrite then
        let sender = endpointSenderForRecv lane.Req
        let struct (index, fb) = receiveBlock lane.Req
        let saved =
            match lane.Blocks with
            | Some grant when sender > 0 && lane.Active && fb <> noFrozenBuf ->
                match bufFrozenBytes fb BlockLease.BlockSize with
                | Some data -> blockSucceeded (BlockLease.writeBlock grant index data 0)
                | None -> false
            | _ -> false
        bufFrozenRelease fb
        blockReply lane sender saved
    elif len = projectWrite then
        let sender = endpointSenderForRecv lane.Req
        let struct (artifact, data) = receiveProject lane.Req
        let saved =
            match lane.Project, lane.Dir, data with
            | Some (PodmanC _), _, _ when artifact -> false
            | Some project, Some dir, Some bytes ->
                match VfsScope.write dir (projectName project artifact) bytes with
                | VfsScope.Ok () -> true
                | _ -> false
            | _ -> false
        endpointTrySendTo lane.Resp sender (if saved then 1 else 2) |> ignore
    elif len = recSize then
        let sender = endpointSenderForRecv lane.Req
        let ok = endpointReadRecord lane.Req scratch (recSize * 1<bytes>)
        if ok = 1 && sender > 0 then
            let op = kRd32 scratch 0<bytes>
            let arg = kRd32 scratch 4<bytes>
            if op = opGetInfo then
                let blocks =
                    match lane.Blocks with
                    | Some s ->
                        match BlockLease.capacity s with
                        | BlockLease.Ok n -> n
                        | BlockLease.Err _ -> 0
                    | None -> 0
                let packed = ((lane.Gen &&& 0x7FFF) <<< 16) ||| (min blocks 0xFFFF)
                endpointTrySendTo lane.Resp sender packed |> ignore
            elif op = opBuildProject then
                let sent =
                    match lane.Project, lane.Dir with
                    | Some (PodmanC build), Some dir when VfsScope.isLive dir ->
                        match build () with
                        | Ok message -> sendProject lane.Resp projectData true (asciiBytes message)
                        | Error reason -> sendProject lane.Resp projectData false (asciiBytes reason)
                    | _ -> false
                if not sent then endpointTrySendTo lane.Resp sender 2 |> ignore
            elif op = opReadProject then
                let artifact = arg = 1
                let reply =
                    match lane.Project, lane.Dir with
                    | Some project, Some dir when arg = 0 || artifact ->
                        match VfsScope.read dir (projectName project artifact) with
                        | VfsScope.Ok data when sendProject lane.Resp projectData artifact data -> 0
                        | VfsScope.Err VfsScope.NotFound -> projectMissing
                        | _ -> 2
                    | _ -> 2
                if reply <> 0 then endpointTrySendTo lane.Resp sender reply |> ignore
            else
                match lane.Blocks with
                | Some grant when op = opBegin && not lane.Active && arg = 0 ->
                    match BlockLease.capacity grant with
                    | BlockLease.Ok n when n > 0 ->
                        lane.Active <- true
                        blockReply lane sender true
                    | _ -> blockReply lane sender false
                | Some _ when op = opEnd && lane.Active && arg = 0 ->
                    lane.Active <- false
                    blockReply lane sender true
                | Some grant when op = opReadBlock && lane.Active ->
                    if not (sendBlock lane grant arg buffer) then blockReply lane sender false
                | Some grant when op = opFlush && lane.Active && arg = 0 ->
                    blockReply lane sender (blockSucceeded (BlockLease.flush grant))
                | _ -> blockReply lane sender false

// Serialize a multi-request event across windows of the same profile. Other
// profiles and project lanes stay serviceable. Closing the owner releases it.
let private blocked (srv: Server) (lane: Lane) =
    let mutable busy = false
    if lane.Blocks.IsSome && not lane.Active then
        let mutable i = 0
        while not busy && i < srv.Lanes.Count do
            let other = srv.Lanes.[i]
            busy <- other.Active && other.ProfileId = lane.ProfileId
            i <- i + 1
    busy

let addRequests (srv: Server) scratch (events: ResizeArray<Event>) =
    for i = 0 to srv.Lanes.Count - 1 do
        let lane = srv.Lanes.[i]
        if laneValid lane && not (blocked srv lane) then
            events.Add(Wrap(EndpointRecv lane.Req, fun len ->
                let active = lane.Active
                serveLane lane scratch srv.ReadBuffer len
                if lane.Closed || active <> lane.Active then 1 else 0))
