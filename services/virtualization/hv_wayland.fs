module HvWayland

open Wayland

// Per-stream adapter between RWL1 (vsock port 5000) and the Wayland server.
let private maxOutFrames = 512

type Outbox =
    { Frames: byte[] option[]
      mutable Count: int }

type Session =
    { Rwl1: HvVsock.Rwl1Session
      Protocol: WaylandServer
      Out: Outbox }

let private enqueue (out: Outbox) (event: byte[]) : bool =
    if out.Count >= out.Frames.Length then false
    else
        match HvVsock.encodeRwl1Wire event with
        | None -> false
        | Some frame ->
            out.Frames.[out.Count] <- Some frame
            out.Count <- out.Count + 1
            true

let drainOutFrames (session: Session) : byte[][] =
    let out = session.Out
    let frames = Array.zeroCreate<byte[]> out.Count
    for i = 0 to out.Count - 1 do
        frames.[i] <- out.Frames.[i].Value
        out.Frames.[i] <- None
    out.Count <- 0
    frames

let private createSession (rwl1: HvVsock.Rwl1Session) (dma: Wayland.DmaBackend option) : Session =
    let out = { Frames = Array.zeroCreate<byte[] option> maxOutFrames; Count = 0 }
    let borrowPool = fun (poolId: uint32) -> HvVsock.rwl1BorrowPoolBytes rwl1 poolId
    let trySendEvent = fun (bytes: byte[]) -> enqueue out bytes
    let protocol =
        match dma with
        | None -> Wayland.createServer borrowPool trySendEvent
        | Some backend -> Wayland.createDmaServer backend borrowPool trySendEvent
    { Rwl1 = rwl1; Protocol = protocol; Out = out }

let createServer (rwl1: HvVsock.Rwl1Session) : Session =
    createSession rwl1 None

// Also offers zwp_linux_dmabuf_v1. The host picks the streams that get this;
// nothing a guest sends can turn it on. SHM works as in createServer.
let createDmaServer (rwl1: HvVsock.Rwl1Session) (backend: Wayland.DmaBackend) : Session =
    createSession rwl1 (Some backend)

let createDefaultServer (marking: HvVsock.Rwl1Marking) : Session =
    let rwl1 =
        HvVsock.createRwl1Session
            marking
            MAX_POOLS
            (uint64 MAX_POOL_BYTES)
            (uint64 MAX_POOL_BYTES * 2UL)
            true
            (HvVsock.RWL1_HEADER_SIZE + HvVsock.RWL1_MAX_PAYLOAD)
    createServer rwl1

let private applyFrame (srv: WaylandServer) (frame: HvVsock.Rwl1Frame) : Result<unit, string> =
    match frame with
    | HvVsock.Rwl1Wire data -> feedWireBytes srv data
    | HvVsock.Rwl1ShmCreate (poolId, size) -> registerPool srv poolId size
    | HvVsock.Rwl1ShmData _ -> Ok () // The RWL1 session has already updated the backing bytes.
    | HvVsock.Rwl1ShmResize (poolId, size) -> resizePool srv poolId size
    | HvVsock.Rwl1ShmClose poolId -> closePool srv poolId

let feedRwl1Bytes (srv: Session) (chunk: byte[]) (off: int) (len: int) : Result<unit, string> =
    // Ordered dispatch: a commit must snapshot its pool before later SHM frames in
    // the same chunk overwrite or close it.
    match HvVsock.rwl1FeedOrdered srv.Rwl1 chunk off len (fun frame -> applyFrame srv.Protocol frame) with
    | HvVsock.Rwl1FeedOk -> Ok ()
    | HvVsock.Rwl1FeedRejected reason -> Error reason // Already recorded by the protocol server.
    | HvVsock.Rwl1FeedFailed e ->
        let msg = HvVsock.rwl1ErrorText e
        srv.Protocol.ErrorCount <- srv.Protocol.ErrorCount + 1
        srv.Protocol.LastError <- Some msg
        Error msg

let feedRwl1Frame (srv: Session) (frame: HvVsock.Rwl1Frame) : Result<unit, string> =
    let encodedOpt =
        match frame with
        | HvVsock.Rwl1Wire data -> HvVsock.encodeRwl1Wire data
        | HvVsock.Rwl1ShmCreate (poolId, size) -> HvVsock.encodeRwl1ShmCreate poolId size
        | HvVsock.Rwl1ShmData (poolId, offset, data) -> HvVsock.encodeRwl1ShmData poolId offset data
        | HvVsock.Rwl1ShmResize (poolId, newSize) -> HvVsock.encodeRwl1ShmResize poolId newSize
        | HvVsock.Rwl1ShmClose poolId -> HvVsock.encodeRwl1ShmClose poolId
    match encodedOpt with
    | None ->
        let msg = "rwl1_encode_failed"
        srv.Protocol.ErrorCount <- srv.Protocol.ErrorCount + 1
        srv.Protocol.LastError <- Some msg
        Error msg
    | Some bytes ->
        feedRwl1Bytes srv bytes 0 bytes.Length
