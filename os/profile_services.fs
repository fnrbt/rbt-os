module ProfileServices

// ============================================================================
// ProfileStore/1 — Virtualized per-profile storage & config capability.
//
// From an app's perspective this is simply an ordinary OS service endpoint
// (raw 4 KiB BlockLease + scoped VfsScope private dir + config.kv). The app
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
let private opGetCounter = 2
[<Literal>]
let private opSetCounter = 3
[<Literal>]
let private recSize = 8
[<Literal>]
let private counterMagic = 0x52425053 // "RBPS"

type Client =
    { Provider: ProcIdentity
      Req: SendEndpoint
      Resp: RecvEndpoint }

type Lane =
    { ProfileId: string
      Gen: int
      Blocks: BlockLease.SessionGrant option
      Dir: VfsScope.Grant option
      Req: RecvEndpoint
      Resp: SendEndpoint
      mutable Closed: bool }

type Server =
    { Provider: ProcIdentity
      Lanes: ResizeArray<Lane>
      ScratchBlock: byte[] }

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
        if int64 l.Req <> 0L then endpointCloseRecv l.Req |> ignore
        if int64 l.Resp <> 0L then endpointCloseSend l.Resp |> ignore

let laneValid (l: Lane) : bool =
    not l.Closed && int64 l.Req <> 0L && int64 l.Resp <> 0L

let createServer (provider: ProcIdentity) : Server =
    { Provider = provider
      Lanes = ResizeArray<Lane>()
      ScratchBlock = Array.zeroCreate<byte> BlockLease.BlockSize }

let mintClient (srv: Server) (profileId: string) (gen: int) (blocksOpt: BlockLease.SessionGrant option) (dirOpt: VfsScope.Grant option) : Client =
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
              Req = reqRx
              Resp = respTx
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
                syncUntil (endpointRecvEvent c.Resp) (deadlineInMs 2000L<ms>)

/// Returns struct (gen, blocks).
let getInfo (c: Client) : struct (int * int) =
    let reply = sendOp c opGetInfo 0
    if reply <= 0 || reply = ENDPOINT_CLOSED then struct (0, 0)
    else struct ((reply >>> 16) &&& 0xFFFF, reply &&& 0xFFFF)

/// Returns persisted non-negative counter (0 if empty or error).
let getCounter (c: Client) : int =
    let reply = sendOp c opGetCounter 0
    if reply <= 0 || reply = ENDPOINT_CLOSED then 0
    else reply - 1

/// Writes counter to BlockLease block 0 + VfsScope config.kv.
let setCounter (c: Client) (value: int) : bool =
    let v = if value < 0 then 0 else value
    let reply = sendOp c opSetCounter v
    reply > 0 && reply <> ENDPOINT_CLOSED

let private asciiBytes (s: string) : byte[] =
    let out = Array.zeroCreate<byte> s.Length
    for i = 0 to s.Length - 1 do
        out.[i] <- byte (int s.[i])
    out

let private asciiOfBytes (b: byte[]) : string =
    let mutable s = ""
    for i = 0 to b.Length - 1 do
        s <- s + string (char (int b.[i]))
    s

let private readI32LE (b: byte[]) (off: int) : int =
    (int b.[off]) |||
    (int b.[off + 1] <<< 8) |||
    (int b.[off + 2] <<< 16) |||
    (int b.[off + 3] <<< 24)

let private writeI32LE (b: byte[]) (off: int) (v: int) =
    b.[off] <- byte (v &&& 0xFF)
    b.[off + 1] <- byte ((v >>> 8) &&& 0xFF)
    b.[off + 2] <- byte ((v >>> 16) &&& 0xFF)
    b.[off + 3] <- byte ((v >>> 24) &&& 0xFF)

let private parseConfigCounter (text: string) : int option =
    let key = "counter="
    let mutable pos = 0
    let mutable found = None
    while found.IsNone && pos + key.Length <= text.Length do
        if text.Substring(pos, key.Length) = key then
            let mutable i = pos + key.Length
            let mutable acc = 0
            let mutable digits = 0
            while i < text.Length && text.[i] >= '0' && text.[i] <= '9' do
                acc <- acc * 10 + (int text.[i] - int '0')
                digits <- digits + 1
                i <- i + 1
            if digits > 0 then found <- Some acc
        pos <- pos + 1
    found

let writeConfigKv (dir: VfsScope.Grant) (profileId: string) (gen: int) (counter: int) : bool =
    let content = "profile=" + profileId + "\ngen=" + string gen + "\ncounter=" + string counter + "\n"
    match VfsScope.write dir "config.kv" (asciiBytes content) with
    | VfsScope.Ok () -> true
    | VfsScope.Err _ -> false

let private readCounter (lane: Lane) (blk: byte[]) : int =
    let mutable fromBlock = None
    match lane.Blocks with
    | Some s ->
        match BlockLease.readBlock s 0 blk 0 with
        | BlockLease.Ok () when readI32LE blk 0 = counterMagic ->
            let v = readI32LE blk 4
            if v >= 0 then fromBlock <- Some v
        | _ -> ()
    | None -> ()
    match fromBlock with
    | Some v -> v
    | None ->
        match lane.Dir with
        | Some dir ->
            match VfsScope.read dir "config.kv" with
            | VfsScope.Ok bytes ->
                match parseConfigCounter (asciiOfBytes bytes) with
                | Some v -> v
                | None -> 0
            | VfsScope.Err _ -> 0
        | None -> 0

let private writeCounter (lane: Lane) (blk: byte[]) (value: int) : bool =
    let mutable ok = false
    match lane.Blocks with
    | Some s ->
        for i = 0 to 15 do blk.[i] <- 0uy
        writeI32LE blk 0 counterMagic
        writeI32LE blk 4 value
        match BlockLease.writeBlock s 0 blk 0 with
        | BlockLease.Ok () ->
            match BlockLease.flush s with
            | BlockLease.Ok () -> ok <- true
            | BlockLease.Err _ -> ()
        | BlockLease.Err _ -> ()
    | None -> ()
    match lane.Dir with
    | Some dir ->
        if writeConfigKv dir lane.ProfileId lane.Gen value then ok <- true
    | None -> ()
    if ok then
        putS "[PROFILE-SVC] persisted "
        putS lane.ProfileId
        putS " counter="
        putd value
        putS " (BlockLease+VfsScope)\n"
    ok

let private serveLane (srv: Server) (lane: Lane) (scratch: KPtr) (len: int) =
    if len = ENDPOINT_CLOSED then
        closeLane lane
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
                let packed = ((lane.Gen &&& 0x7FFF) <<< 16) ||| (blocks &&& 0xFFFF)
                endpointTrySendTo lane.Resp sender packed |> ignore
            elif op = opGetCounter then
                let v = readCounter lane srv.ScratchBlock
                endpointTrySendTo lane.Resp sender (v + 1) |> ignore
            elif op = opSetCounter then
                let rc = if writeCounter lane srv.ScratchBlock (max 0 arg) then 1 else 0
                endpointTrySendTo lane.Resp sender rc |> ignore
            else
                endpointTrySendTo lane.Resp sender 0 |> ignore

let pollOnce (srv: Server) (scratch: KPtr) : bool =
    let mutable hit = false
    for i = 0 to srv.Lanes.Count - 1 do
        let lane = srv.Lanes.[i]
        if laneValid lane then
            let ev = trySync (endpointRecvEvent lane.Req)
            if ev <> NOT_READY then
                hit <- true
                serveLane srv lane scratch ev
    hit
