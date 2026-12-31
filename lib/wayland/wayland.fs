module Wayland

open WaylandWire

// One server per client. A pool borrow is valid for the duration of a
// request; surface commits snapshot only the attached buffer before release.

// Resource limits (fail-closed)
let MAX_DIMENSION = 4096
let MAX_POOL_BYTES = 67108864 // 64 MiB
let MAX_SURFACES = 64
let MAX_POSITIONERS = 64
let MAX_POPUPS = 64
let MAX_POOLS = 64
let MAX_BUFFERS = 256
let MAX_OBJECTS = 1024
let MAX_MESSAGE_BYTES = 65536
let MAX_WIRE_BUF_BYTES = 1048576
let MAX_COMMITTED_FRAMES = 64
let MAX_PENDING_FRAME_CBS = 16
let MAX_DMA_PARAMS = 64
let MAX_DMA_WIDTH = 1280
let MAX_DMA_HEIGHT = 800

// ============================================================================
// Server state types
// ============================================================================

// A host-validated import. Generation is the backend's nonzero generation of
// the resource, not a surface mapping generation.
type DmaBuffer =
    { Resource: uint32
      Generation: uint32
      Width: int
      Height: int
      Fourcc: uint32 }

// Supplied only by the host. A guest resource id is a name to be checked here;
// it grants nothing.
type DmaBackend =
    { // resource width height fourcc -> resource generation, or 0 to refuse.
      Query: uint32 -> int -> int -> uint32 -> uint32
      // surfaceId mappingGeneration appId buffer. Captures the image before
      // returning, since the client may reuse it right after; false refuses.
      Present: uint32 -> int64 -> string -> DmaBuffer -> bool }

type CommittedFrame =
    { SurfaceId: uint32
      // Host-assigned and never reused on this stream. Object IDs are the
      // client's to recycle; this names one continuous mapping of a surface.
      Generation: int64
      Width: int
      Height: int
      Stride: int
      Format: uint32
      Title: string
      AppId: string
      Pixels: byte[]
      Offset: int }

type ObjKind =
    | ObjNone
    | ObjDisplay
    | ObjRegistry
    | ObjCallback
    | ObjCompositor
    | ObjRegion
    | ObjSubcompositor
    | ObjSubsurface
    | ObjShm
    | ObjShmPool
    | ObjBuffer
    | ObjSurface
    | ObjXdgWmBase
    | ObjXdgPositioner
    | ObjXdgSurface
    | ObjXdgToplevel
    | ObjXdgPopup
    | ObjXdgDecorationManager
    | ObjXdgToplevelDecoration
    | ObjOutput
    | ObjSeat
    | ObjPointer
    | ObjKeyboard
    | ObjDataDeviceManager
    | ObjDataDevice
    | ObjDataSource
    | ObjViewporter
    | ObjViewport
    | ObjLinuxDmabuf
    | ObjDmaParams

type ObjEntry =
    { mutable InUse: bool
      mutable Id: uint32
      mutable Kind: ObjKind
      mutable Version: uint32 }

// The single plane is validated by add, so only what create needs is kept.
type DmaParamsEntry =
    { mutable InUse: bool
      mutable ParamsId: uint32
      mutable Used: bool
      mutable HasPlane: bool
      mutable PlaneStride: uint32
      mutable PlaneResource: uint32 }

type PoolLink =
    { mutable InUse: bool
      mutable PoolId: uint32
      mutable DeclaredSize: uint32
      mutable ShmSize: uint32
      mutable HasCreatePool: bool
      mutable HasShmCreate: bool }

type BufferEntry =
    { mutable InUse: bool
      mutable BufferId: uint32
      mutable PoolId: uint32
      mutable Offset: int
      mutable Width: int
      mutable Height: int
      mutable Stride: int
      mutable Format: uint32
      mutable Dma: DmaBuffer option
      // Never reused on this stream; zero for SHM.
      mutable DmaSerial: int64 }

type SurfaceEntry =
    { mutable InUse: bool
      mutable SurfaceId: uint32
      mutable HasPendingBuffer: bool
      mutable PendingBufferId: uint32
      // DmaSerial of the buffer attached, so that a recycled wl_buffer id
      // cannot stand in for it at commit.
      mutable PendingDmaSerial: int64
      mutable BufferScale: int
      mutable BufferTransform: int
      mutable ViewportId: uint32
      // Pending source in wl_fixed units; zero width means unset.
      mutable SrcX: int
      mutable SrcY: int
      mutable SrcW: int
      mutable SrcH: int
      mutable DstW: int
      mutable DstH: int
      mutable MappingChanged: bool
      // A viewport-only commit must not read SHM after wl_buffer.release.
      // Present exactly while mapped, so it also carries the generation.
      mutable RawFrame: CommittedFrame option
      // RawFrame describes a host-captured image and has no pixels to map.
      mutable RawIsDma: bool
      mutable EmptyCommitConfigured: bool
      mutable XdgSurfaceId: uint32
      mutable ToplevelId: uint32
      mutable PopupId: uint32
      mutable GeoX: int
      mutable GeoY: int
      mutable GeoW: int
      mutable GeoH: int
      // First configure of the live toplevel role; zero without one.
      mutable FirstConfigureSerial: uint32
      mutable LastConfigureSerial: uint32
      mutable LastAckedSerial: uint32
      mutable Title: string
      mutable AppId: string
      mutable MinW: int
      mutable MinH: int
      mutable MaxW: int
      mutable MaxH: int
      PendingFrameCbs: uint32[]
      mutable PendingFrameCbCount: int }

type PositionerEntry =
    { mutable InUse: bool
      mutable PositionerId: uint32
      mutable SizeW: int
      mutable SizeH: int
      mutable AnchorX: int
      mutable AnchorY: int
      mutable AnchorW: int
      mutable AnchorH: int
      mutable Anchor: uint32
      mutable Gravity: uint32
      mutable ConstraintAdj: uint32
      mutable OffsetX: int
      mutable OffsetY: int }

type PopupEntry =
    { mutable InUse: bool
      mutable PopupId: uint32
      mutable XdgSurfaceId: uint32
      mutable ParentXdgSurfaceId: uint32
      mutable X: int
      mutable Y: int
      mutable Width: int
      mutable Height: int
      mutable Grabbed: bool
      mutable GrabSeatId: uint32
      mutable GrabSerial: uint32 }

type WaylandServer =
    { BorrowPool: uint32 -> byte[] option
      TrySendEvent: byte[] -> bool
      // Fixed at construction by the host. None means no DMA global at all.
      DmaBackend: DmaBackend option
      DmaParams: DmaParamsEntry[]
      mutable NextDmaSerial: int64
      Objects: ObjEntry[]
      mutable ObjectCount: int
      Pools: PoolLink[]
      Buffers: BufferEntry[]
      Surfaces: SurfaceEntry[]
      mutable SurfaceCount: int
      Positioners: PositionerEntry[]
      Popups: PopupEntry[]
      mutable WireBuf: byte[]
      mutable WireLen: int
      Committed: CommittedFrame option[]
      mutable CommittedHead: int
      mutable CommittedTail: int
      mutable CommittedCount: int
      mutable NextGeneration: int64
      mutable NextSerial: uint32
      mutable TimestampMs: uint32
      mutable LastPongSerial: uint32
      mutable DefaultWidth: int
      mutable DefaultHeight: int
      mutable ErrorCount: int
      mutable LastError: string option }

let private initSurface () : SurfaceEntry =
    { InUse = false
      SurfaceId = 0u
      HasPendingBuffer = false
      PendingBufferId = 0u
      PendingDmaSerial = 0L
      BufferScale = 1
      BufferTransform = 0
      ViewportId = 0u
      SrcX = 0
      SrcY = 0
      SrcW = 0
      SrcH = 0
      DstW = 0
      DstH = 0
      MappingChanged = false
      RawFrame = None
      RawIsDma = false
      EmptyCommitConfigured = false
      XdgSurfaceId = 0u
      ToplevelId = 0u
      PopupId = 0u
      GeoX = 0
      GeoY = 0
      GeoW = 0
      GeoH = 0
      FirstConfigureSerial = 0u
      LastConfigureSerial = 0u
      LastAckedSerial = 0u
      Title = ""
      AppId = ""
      MinW = 0
      MinH = 0
      MaxW = 0
      MaxH = 0
      PendingFrameCbs = Array.zeroCreate<uint32> MAX_PENDING_FRAME_CBS
      PendingFrameCbCount = 0 }

let private buildServer (dmaBackend: DmaBackend option) (borrowPool: uint32 -> byte[] option)
                        (trySendEvent: byte[] -> bool) : WaylandServer =
    let dmaParams = Array.zeroCreate<DmaParamsEntry> (if dmaBackend.IsSome then MAX_DMA_PARAMS else 0)
    let mutable d = 0
    while d < dmaParams.Length do
        dmaParams.[d] <-
            { InUse = false
              ParamsId = 0u
              Used = false
              HasPlane = false
              PlaneStride = 0u
              PlaneResource = 0u }
        d <- d + 1

    let objects = Array.zeroCreate<ObjEntry> MAX_OBJECTS
    let mutable i = 0
    while i < MAX_OBJECTS do
        objects.[i] <- { InUse = false; Id = 0u; Kind = ObjNone; Version = 0u }
        i <- i + 1
    objects.[0].InUse <- true
    objects.[0].Id <- WL_DISPLAY_ID
    objects.[0].Kind <- ObjDisplay
    objects.[0].Version <- 1u

    let pools = Array.zeroCreate<PoolLink> MAX_POOLS
    let mutable p = 0
    while p < MAX_POOLS do
        pools.[p] <-
            { InUse = false
              PoolId = 0u
              DeclaredSize = 0u
              ShmSize = 0u
              HasCreatePool = false
              HasShmCreate = false }
        p <- p + 1

    let buffers = Array.zeroCreate<BufferEntry> MAX_BUFFERS
    let mutable b = 0
    while b < MAX_BUFFERS do
        buffers.[b] <-
            { InUse = false
              BufferId = 0u
              PoolId = 0u
              Offset = 0
              Width = 0
              Height = 0
              Stride = 0
              Format = 0u
              Dma = None
              DmaSerial = 0L }
        b <- b + 1

    let surfaces = Array.zeroCreate<SurfaceEntry> MAX_SURFACES
    let mutable s = 0
    while s < MAX_SURFACES do
        surfaces.[s] <- initSurface ()
        s <- s + 1

    let positioners = Array.zeroCreate<PositionerEntry> MAX_POSITIONERS
    let mutable pos = 0
    while pos < MAX_POSITIONERS do
        positioners.[pos] <-
            { InUse = false
              PositionerId = 0u
              SizeW = 0
              SizeH = 0
              AnchorX = 0
              AnchorY = 0
              AnchorW = 0
              AnchorH = 0
              Anchor = 0u
              Gravity = 0u
              ConstraintAdj = 0u
              OffsetX = 0
              OffsetY = 0 }
        pos <- pos + 1

    let popups = Array.zeroCreate<PopupEntry> MAX_POPUPS
    let mutable pop = 0
    while pop < MAX_POPUPS do
        popups.[pop] <-
            { InUse = false
              PopupId = 0u
              XdgSurfaceId = 0u
              ParentXdgSurfaceId = 0u
              X = 0
              Y = 0
              Width = 0
              Height = 0
              Grabbed = false
              GrabSeatId = 0u
              GrabSerial = 0u }
        pop <- pop + 1

    { BorrowPool = borrowPool
      TrySendEvent = trySendEvent
      DmaBackend = dmaBackend
      DmaParams = dmaParams
      NextDmaSerial = 1L
      Objects = objects
      ObjectCount = 1
      Pools = pools
      Buffers = buffers
      Surfaces = surfaces
      SurfaceCount = 0
      Positioners = positioners
      Popups = popups
      WireBuf = Array.zeroCreate<byte> 4096
      WireLen = 0
      Committed = Array.zeroCreate<CommittedFrame option> MAX_COMMITTED_FRAMES
      CommittedHead = 0
      CommittedTail = 0
      CommittedCount = 0
      NextGeneration = 1L
      NextSerial = 1u
      TimestampMs = 16u
      LastPongSerial = 0u
      DefaultWidth = DEFAULT_OUTPUT_WIDTH
      DefaultHeight = DEFAULT_OUTPUT_HEIGHT
      ErrorCount = 0
      LastError = None }

let createServer (borrowPool: uint32 -> byte[] option) (trySendEvent: byte[] -> bool) : WaylandServer =
    buildServer None borrowPool trySendEvent

let createDmaServer (backend: DmaBackend) (borrowPool: uint32 -> byte[] option)
                    (trySendEvent: byte[] -> bool) : WaylandServer =
    buildServer (Some backend) borrowPool trySendEvent

let private allocSerial (srv: WaylandServer) : uint32 =
    let s = srv.NextSerial
    srv.NextSerial <- if s = 0xFFFFFFFFu then 1u else s + 1u
    s

let queuePing (srv: WaylandServer) (wmBaseId: uint32) : uint32 option =
    let serial = allocSerial srv
    if srv.TrySendEvent (encodeXdgWmBasePing wmBaseId serial) then Some serial
    else None

let private enqueueCommitted (srv: WaylandServer) (frame: CommittedFrame) : bool =
    if srv.CommittedCount >= MAX_COMMITTED_FRAMES then
        false
    else
        srv.Committed.[srv.CommittedHead] <- Some frame
        srv.CommittedHead <- (srv.CommittedHead + 1) % MAX_COMMITTED_FRAMES
        srv.CommittedCount <- srv.CommittedCount + 1
        true

let takeCommittedFrame (srv: WaylandServer) : CommittedFrame option =
    if srv.CommittedCount = 0 then
        None
    else
        let f = srv.Committed.[srv.CommittedTail]
        srv.Committed.[srv.CommittedTail] <- None
        srv.CommittedTail <- (srv.CommittedTail + 1) % MAX_COMMITTED_FRAMES
        srv.CommittedCount <- srv.CommittedCount - 1
        f

let drainCommittedFrames (srv: WaylandServer) : CommittedFrame[] =
    let n = srv.CommittedCount
    let out = Array.zeroCreate<CommittedFrame> n
    let mutable i = 0
    while i < n do
        match takeCommittedFrame srv with
        | Some f -> out.[i] <- f
        | None -> ()
        i <- i + 1
    out

// Imported images are shown during commit, but queued SHM frames only after
// the whole read. Drop the older ones or they would replace the import.
let private dropQueuedFrames (srv: WaylandServer) (surfaceId: uint32) : unit =
    let mutable left = srv.CommittedCount
    while left > 0 do
        match takeCommittedFrame srv with
        | Some f when f.SurfaceId <> surfaceId -> enqueueCommitted srv f |> ignore
        | _ -> ()
        left <- left - 1

// ============================================================================
// Object, pool, buffer, and surface tables
// ============================================================================

let private findObjIdx (srv: WaylandServer) (id: uint32) : int =
    if id = 0u then -1
    else
        let mutable found = -1
        let mutable i = 0
        while i < MAX_OBJECTS && found < 0 do
            if srv.Objects.[i].InUse && srv.Objects.[i].Id = id then
                found <- i
            i <- i + 1
        found

let private allocObj (srv: WaylandServer) (id: uint32) (kind: ObjKind) (version: uint32) : Result<unit, string> =
    if id = 0u then Error "invalid_object_id"
    elif findObjIdx srv id >= 0 then Error "object_id_in_use"
    else
        let mutable found = -1
        let mutable i = 0
        while i < MAX_OBJECTS && found < 0 do
            if not srv.Objects.[i].InUse then
                found <- i
            i <- i + 1
        if found < 0 then Error "object_table_full"
        else
            let e = srv.Objects.[found]
            e.InUse <- true
            e.Id <- id
            e.Kind <- kind
            e.Version <- version
            srv.ObjectCount <- srv.ObjectCount + 1
            Ok ()

let private freeObj (srv: WaylandServer) (id: uint32) (emitDeleteId: bool) : unit =
    let idx = findObjIdx srv id
    if idx >= 0 then
        let e = srv.Objects.[idx]
        e.InUse <- false
        e.Id <- 0u
        e.Kind <- ObjNone
        e.Version <- 0u
        srv.ObjectCount <- srv.ObjectCount - 1
    if emitDeleteId && id <> 0u && id <> WL_DISPLAY_ID then
        srv.TrySendEvent (encodeDisplayDeleteId id) |> ignore

let private failProtocol (srv: WaylandServer) (objId: uint32) (code: uint32) (msg: string) : Result<unit, string> =
    srv.ErrorCount <- srv.ErrorCount + 1
    srv.LastError <- Some msg
    srv.TrySendEvent (encodeDisplayError objId code msg) |> ignore
    Error msg

let private findPoolIdx (srv: WaylandServer) (poolId: uint32) : int =
    if poolId = 0u then -1
    else
        let mutable found = -1
        let mutable i = 0
        while i < MAX_POOLS && found < 0 do
            if srv.Pools.[i].InUse && srv.Pools.[i].PoolId = poolId then
                found <- i
            i <- i + 1
        found

let private allocOrGetPool (srv: WaylandServer) (poolId: uint32) : int =
    let existing = findPoolIdx srv poolId
    if existing >= 0 then existing
    else
        let mutable found = -1
        let mutable i = 0
        while i < MAX_POOLS && found < 0 do
            if not srv.Pools.[i].InUse then
                found <- i
            i <- i + 1
        if found >= 0 then
            let p = srv.Pools.[found]
            p.InUse <- true
            p.PoolId <- poolId
            p.DeclaredSize <- 0u
            p.ShmSize <- 0u
            p.HasCreatePool <- false
            p.HasShmCreate <- false
        found

let private maybeReleasePoolLink (p: PoolLink) : unit =
    if not p.HasCreatePool && not p.HasShmCreate then
        p.InUse <- false
        p.PoolId <- 0u
        p.DeclaredSize <- 0u
        p.ShmSize <- 0u

let private effectivePoolSize (p: PoolLink) : uint32 =
    if p.HasCreatePool && p.HasShmCreate then
        if p.DeclaredSize < p.ShmSize then p.DeclaredSize else p.ShmSize
    elif p.HasCreatePool then p.DeclaredSize
    elif p.HasShmCreate then p.ShmSize
    else 0u

let private findBufferIdx (srv: WaylandServer) (bufId: uint32) : int =
    if bufId = 0u then -1
    else
        let mutable found = -1
        let mutable i = 0
        while i < MAX_BUFFERS && found < 0 do
            if srv.Buffers.[i].InUse && srv.Buffers.[i].BufferId = bufId then
                found <- i
            i <- i + 1
        found

let private allocBufferSlot (srv: WaylandServer) : int =
    let mutable found = -1
    let mutable i = 0
    while i < MAX_BUFFERS && found < 0 do
        if not srv.Buffers.[i].InUse then
            found <- i
        i <- i + 1
    found

let private freeBuffer (srv: WaylandServer) (bufId: uint32) : unit =
    let idx = findBufferIdx srv bufId
    if idx >= 0 then
        let b = srv.Buffers.[idx]
        b.InUse <- false
        b.BufferId <- 0u
        b.PoolId <- 0u
        b.Offset <- 0
        b.Width <- 0
        b.Height <- 0
        b.Stride <- 0
        b.Format <- 0u
        b.Dma <- None
        b.DmaSerial <- 0L

let private findDmaParamsIdx (srv: WaylandServer) (paramsId: uint32) : int =
    if paramsId = 0u then -1
    else
        let mutable found = -1
        let mutable i = 0
        while i < srv.DmaParams.Length && found < 0 do
            if srv.DmaParams.[i].InUse && srv.DmaParams.[i].ParamsId = paramsId then
                found <- i
            i <- i + 1
        found

let private freeDmaParamsSlot (srv: WaylandServer) : int =
    let mutable found = -1
    let mutable i = 0
    while i < srv.DmaParams.Length && found < 0 do
        if not srv.DmaParams.[i].InUse then
            found <- i
        i <- i + 1
    found

let private resetDmaParams (p: DmaParamsEntry) (paramsId: uint32) : unit =
    p.InUse <- paramsId <> 0u
    p.ParamsId <- paramsId
    p.Used <- false
    p.HasPlane <- false
    p.PlaneStride <- 0u
    p.PlaneResource <- 0u

let private findSurfaceIdx (srv: WaylandServer) (surfId: uint32) : int =
    if surfId = 0u then -1
    else
        let mutable found = -1
        let mutable i = 0
        while i < MAX_SURFACES && found < 0 do
            if srv.Surfaces.[i].InUse && srv.Surfaces.[i].SurfaceId = surfId then
                found <- i
            i <- i + 1
        found

let private findSurfaceByXdg (srv: WaylandServer) (xdgSurfId: uint32) : int =
    if xdgSurfId = 0u then -1
    else
        let mutable found = -1
        let mutable i = 0
        while i < MAX_SURFACES && found < 0 do
            if srv.Surfaces.[i].InUse && srv.Surfaces.[i].XdgSurfaceId = xdgSurfId then
                found <- i
            i <- i + 1
        found

let private findSurfaceByToplevel (srv: WaylandServer) (toplevelId: uint32) : int =
    if toplevelId = 0u then -1
    else
        let mutable found = -1
        let mutable i = 0
        while i < MAX_SURFACES && found < 0 do
            if srv.Surfaces.[i].InUse && srv.Surfaces.[i].ToplevelId = toplevelId then
                found <- i
            i <- i + 1
        found

let private allocSurface (srv: WaylandServer) (surfId: uint32) : int =
    if srv.SurfaceCount >= MAX_SURFACES then -1
    else
        let mutable found = -1
        let mutable i = 0
        while i < MAX_SURFACES && found < 0 do
            if not srv.Surfaces.[i].InUse then
                found <- i
            i <- i + 1
        if found >= 0 then
            let s = srv.Surfaces.[found]
            s.InUse <- true
            s.SurfaceId <- surfId
            s.HasPendingBuffer <- false
            s.PendingBufferId <- 0u
            s.PendingDmaSerial <- 0L
            s.RawIsDma <- false
            s.FirstConfigureSerial <- 0u
            s.BufferScale <- 1
            s.BufferTransform <- 0
            s.ViewportId <- 0u
            s.SrcX <- 0
            s.SrcY <- 0
            s.SrcW <- 0
            s.SrcH <- 0
            s.DstW <- 0
            s.DstH <- 0
            s.MappingChanged <- false
            s.EmptyCommitConfigured <- false
            s.XdgSurfaceId <- 0u
            s.ToplevelId <- 0u
            s.PopupId <- 0u
            s.GeoX <- 0
            s.GeoY <- 0
            s.GeoW <- 0
            s.GeoH <- 0
            s.LastConfigureSerial <- 0u
            s.LastAckedSerial <- 0u
            s.Title <- ""
            s.AppId <- ""
            s.MinW <- 0
            s.MinH <- 0
            s.MaxW <- 0
            s.MaxH <- 0
            s.PendingFrameCbCount <- 0
            srv.SurfaceCount <- srv.SurfaceCount + 1
        found

let private freeSurface (srv: WaylandServer) (surfId: uint32) : unit =
    let idx = findSurfaceIdx srv surfId
    if idx >= 0 then
        let s = srv.Surfaces.[idx]
        s.InUse <- false
        s.SurfaceId <- 0u
        s.HasPendingBuffer <- false
        s.PendingBufferId <- 0u
        s.ViewportId <- 0u
        s.RawFrame <- None
        s.EmptyCommitConfigured <- false
        s.XdgSurfaceId <- 0u
        s.ToplevelId <- 0u
        s.PopupId <- 0u
        s.PendingFrameCbCount <- 0
        srv.SurfaceCount <- srv.SurfaceCount - 1

let private findPositionerIdx (srv: WaylandServer) (posId: uint32) : int =
    if posId = 0u then -1
    else
        let mutable found = -1
        let mutable i = 0
        while i < MAX_POSITIONERS && found < 0 do
            if srv.Positioners.[i].InUse && srv.Positioners.[i].PositionerId = posId then
                found <- i
            i <- i + 1
        found

let private allocPositioner (srv: WaylandServer) (posId: uint32) : int =
    let mutable found = -1
    let mutable i = 0
    while i < MAX_POSITIONERS && found < 0 do
        if not srv.Positioners.[i].InUse then
            found <- i
        i <- i + 1
    if found >= 0 then
        let p = srv.Positioners.[found]
        p.InUse <- true
        p.PositionerId <- posId
        p.SizeW <- 0
        p.SizeH <- 0
        p.AnchorX <- 0
        p.AnchorY <- 0
        p.AnchorW <- 0
        p.AnchorH <- 0
        p.Anchor <- 0u
        p.Gravity <- 0u
        p.ConstraintAdj <- 0u
        p.OffsetX <- 0
        p.OffsetY <- 0
    found

let private freePositioner (srv: WaylandServer) (posId: uint32) : unit =
    let idx = findPositionerIdx srv posId
    if idx >= 0 then
        let p = srv.Positioners.[idx]
        p.InUse <- false
        p.PositionerId <- 0u
        p.SizeW <- 0
        p.SizeH <- 0
        p.AnchorX <- 0
        p.AnchorY <- 0
        p.AnchorW <- 0
        p.AnchorH <- 0
        p.Anchor <- 0u
        p.Gravity <- 0u
        p.ConstraintAdj <- 0u
        p.OffsetX <- 0
        p.OffsetY <- 0

let private findPopupIdx (srv: WaylandServer) (popupId: uint32) : int =
    if popupId = 0u then -1
    else
        let mutable found = -1
        let mutable i = 0
        while i < MAX_POPUPS && found < 0 do
            if srv.Popups.[i].InUse && srv.Popups.[i].PopupId = popupId then
                found <- i
            i <- i + 1
        found

let private allocPopup (srv: WaylandServer) (popupId: uint32) (xdgSurfId: uint32) (parentXdgId: uint32) : int =
    let mutable found = -1
    let mutable i = 0
    while i < MAX_POPUPS && found < 0 do
        if not srv.Popups.[i].InUse then
            found <- i
        i <- i + 1
    if found >= 0 then
        let p = srv.Popups.[found]
        p.InUse <- true
        p.PopupId <- popupId
        p.XdgSurfaceId <- xdgSurfId
        p.ParentXdgSurfaceId <- parentXdgId
        p.X <- 0
        p.Y <- 0
        p.Width <- 1
        p.Height <- 1
        p.Grabbed <- false
        p.GrabSeatId <- 0u
        p.GrabSerial <- 0u
    found

let private freePopup (srv: WaylandServer) (popupId: uint32) : unit =
    let idx = findPopupIdx srv popupId
    if idx >= 0 then
        let p = srv.Popups.[idx]
        p.InUse <- false
        p.PopupId <- 0u
        p.XdgSurfaceId <- 0u
        p.ParentXdgSurfaceId <- 0u
        p.X <- 0
        p.Y <- 0
        p.Width <- 0
        p.Height <- 0
        p.Grabbed <- false
        p.GrabSeatId <- 0u
        p.GrabSerial <- 0u

let private applyPositionerToPopup (pos: PositionerEntry) (popup: PopupEntry) : unit =
    let w =
        if pos.SizeW <= 0 then 1
        elif pos.SizeW > MAX_DIMENSION then MAX_DIMENSION
        else pos.SizeW
    let h =
        if pos.SizeH <= 0 then 1
        elif pos.SizeH > MAX_DIMENSION then MAX_DIMENSION
        else pos.SizeH
    let rawX = int64 pos.AnchorX + int64 pos.OffsetX
    let rawY = int64 pos.AnchorY + int64 pos.OffsetY
    let minCoord = int64 (-MAX_DIMENSION)
    let maxCoord = int64 MAX_DIMENSION
    let x =
        if rawX < minCoord then -MAX_DIMENSION
        elif rawX > maxCoord then MAX_DIMENSION
        else int rawX
    let y =
        if rawY < minCoord then -MAX_DIMENSION
        elif rawY > maxCoord then MAX_DIMENSION
        else int rawY
    popup.X <- x
    popup.Y <- y
    popup.Width <- w
    popup.Height <- h

// ============================================================================
// Emit helpers for globals and configure sequences
// ============================================================================

let private emitToplevelConfigure (srv: WaylandServer) (s: SurfaceEntry) : unit =
    if s.XdgSurfaceId <> 0u && s.ToplevelId <> 0u then
        let states = [| XDG_TOPLEVEL_STATE_ACTIVATED |]
        let serial = allocSerial srv
        s.LastConfigureSerial <- serial
        srv.TrySendEvent (encodeXdgToplevelConfigure s.ToplevelId srv.DefaultWidth srv.DefaultHeight states) |> ignore
        srv.TrySendEvent (encodeXdgSurfaceConfigure s.XdgSurfaceId serial) |> ignore

let private emitPopupConfigure (srv: WaylandServer) (s: SurfaceEntry) (p: PopupEntry) : unit =
    if s.XdgSurfaceId <> 0u && p.PopupId <> 0u then
        let serial = allocSerial srv
        s.LastConfigureSerial <- serial
        srv.TrySendEvent (encodeXdgPopupConfigure p.PopupId p.X p.Y p.Width p.Height) |> ignore
        srv.TrySendEvent (encodeXdgSurfaceConfigure s.XdgSurfaceId serial) |> ignore

let private emitRegistryGlobals (srv: WaylandServer) (registryId: uint32) : unit =
    srv.TrySendEvent (encodeRegistryGlobal registryId GLOBAL_COMPOSITOR "wl_compositor" VER_COMPOSITOR) |> ignore
    srv.TrySendEvent (encodeRegistryGlobal registryId GLOBAL_SHM "wl_shm" VER_SHM) |> ignore
    srv.TrySendEvent (encodeRegistryGlobal registryId GLOBAL_SUBCOMPOSITOR "wl_subcompositor" VER_SUBCOMPOSITOR) |> ignore
    srv.TrySendEvent (encodeRegistryGlobal registryId GLOBAL_XDG_WM_BASE "xdg_wm_base" VER_XDG_WM_BASE) |> ignore
    srv.TrySendEvent (encodeRegistryGlobal registryId GLOBAL_SEAT "wl_seat" VER_SEAT) |> ignore
    srv.TrySendEvent (encodeRegistryGlobal registryId GLOBAL_OUTPUT "wl_output" VER_OUTPUT) |> ignore
    srv.TrySendEvent (encodeRegistryGlobal registryId GLOBAL_DATA_DEVICE_MANAGER "wl_data_device_manager" VER_DATA_DEVICE_MANAGER) |> ignore
    srv.TrySendEvent (encodeRegistryGlobal registryId GLOBAL_XDG_DECORATION_MANAGER "zxdg_decoration_manager_v1" VER_XDG_DECORATION_MANAGER) |> ignore
    srv.TrySendEvent (encodeRegistryGlobal registryId GLOBAL_VIEWPORTER "wp_viewporter" VER_VIEWPORTER) |> ignore
    if srv.DmaBackend.IsSome then
        srv.TrySendEvent (encodeRegistryGlobal registryId GLOBAL_LINUX_DMABUF "zwp_linux_dmabuf_v1" VER_LINUX_DMABUF) |> ignore

let private emitOutputAdvert (srv: WaylandServer) (outputId: uint32) version : unit =
    srv.TrySendEvent
        (encodeOutputGeometry outputId 0 0 320 200 0 "rbt-os" "Virtual" 0)
    |> ignore
    srv.TrySendEvent
        (encodeOutputMode
            outputId
            (WL_OUTPUT_MODE_CURRENT ||| WL_OUTPUT_MODE_PREFERRED)
            DEFAULT_OUTPUT_WIDTH
            DEFAULT_OUTPUT_HEIGHT
            DEFAULT_OUTPUT_REFRESH_MHZ)
    |> ignore
    if version >= 2u then
        srv.TrySendEvent (encodeOutputScale outputId 1) |> ignore
        srv.TrySendEvent (encodeOutputDone outputId) |> ignore

let private emitSeatAdvert (srv: WaylandServer) (seatId: uint32) version : unit =
    srv.TrySendEvent
        (encodeSeatCapabilities seatId (WL_SEAT_CAP_POINTER ||| WL_SEAT_CAP_KEYBOARD))
    |> ignore
    if version >= 2u then srv.TrySendEvent (encodeSeatName seatId "seat0") |> ignore

let private emitShmAdvert (srv: WaylandServer) (shmId: uint32) : unit =
    srv.TrySendEvent (encodeShmFormat shmId WL_SHM_FORMAT_ARGB8888) |> ignore
    srv.TrySendEvent (encodeShmFormat shmId WL_SHM_FORMAT_XRGB8888) |> ignore

// From v3 modifier replaces format; older clients have no handler for it.
let private emitDmabufAdvert (srv: WaylandServer) (dmabufId: uint32) (version: uint32) : bool =
    if version >= 3u then
        srv.TrySendEvent (encodeDmabufModifier dmabufId DRM_FORMAT_ABGR8888 DRM_FORMAT_MOD_LINEAR_HI DRM_FORMAT_MOD_LINEAR_LO)
        && srv.TrySendEvent (encodeDmabufModifier dmabufId DRM_FORMAT_ABGR8888 DRM_FORMAT_MOD_INVALID_HI DRM_FORMAT_MOD_INVALID_LO)
        && srv.TrySendEvent (encodeDmabufModifier dmabufId DRM_FORMAT_XBGR8888 DRM_FORMAT_MOD_LINEAR_HI DRM_FORMAT_MOD_LINEAR_LO)
        && srv.TrySendEvent (encodeDmabufModifier dmabufId DRM_FORMAT_XBGR8888 DRM_FORMAT_MOD_INVALID_HI DRM_FORMAT_MOD_INVALID_LO)
    else
        srv.TrySendEvent (encodeDmabufFormat dmabufId DRM_FORMAT_ABGR8888)
        && srv.TrySendEvent (encodeDmabufFormat dmabufId DRM_FORMAT_XBGR8888)

// ============================================================================
// Request handlers (per interface)
// ============================================================================

let private handleDisplay (srv: WaylandServer) (opcode: uint16) (msg: byte[]) (off: int) (size: int) : Result<unit, string> =
    if opcode = WL_DISPLAY_OP_SYNC then
        if size <> 12 then
            failProtocol srv WL_DISPLAY_ID WL_DISPLAY_ERR_INVALID_METHOD "sync_bad_size"
        else
            let cbId = readU32Le msg (off + 8)
            match allocObj srv cbId ObjCallback 1u with
            | Error e -> failProtocol srv WL_DISPLAY_ID WL_DISPLAY_ERR_INVALID_OBJECT e
            | Ok () ->
                let serial = allocSerial srv
                srv.TrySendEvent (encodeCallbackDone cbId serial) |> ignore
                freeObj srv cbId true
                Ok ()
    elif opcode = WL_DISPLAY_OP_GET_REGISTRY then
        if size <> 12 then
            failProtocol srv WL_DISPLAY_ID WL_DISPLAY_ERR_INVALID_METHOD "get_registry_bad_size"
        else
            let regId = readU32Le msg (off + 8)
            match allocObj srv regId ObjRegistry 1u with
            | Error e -> failProtocol srv WL_DISPLAY_ID WL_DISPLAY_ERR_INVALID_OBJECT e
            | Ok () ->
                emitRegistryGlobals srv regId
                Ok ()
    else
        failProtocol srv WL_DISPLAY_ID WL_DISPLAY_ERR_INVALID_METHOD "display_unknown_opcode"

let private handleRegistry (srv: WaylandServer) (objId: uint32) (opcode: uint16) (msg: byte[]) (off: int) (size: int) : Result<unit, string> =
    if opcode <> WL_REGISTRY_OP_BIND then
        failProtocol srv objId WL_DISPLAY_ERR_INVALID_METHOD "registry_unknown_opcode"
    elif size < 20 then
        failProtocol srv objId WL_DISPLAY_ERR_INVALID_METHOD "registry_bind_short"
    else
        let name = readU32Le msg (off + 8)
        let msgEnd = off + size
        match readWlString msg (off + 12) msgEnd with
        | Error e -> failProtocol srv objId WL_DISPLAY_ERR_INVALID_METHOD e
        | Ok (struct (iface, nextOff)) ->
            if msgEnd - nextOff <> 8 then
                failProtocol srv objId WL_DISPLAY_ERR_INVALID_METHOD "registry_bind_bad_tail"
            else
                let ver = readU32Le msg nextOff
                let newId = readU32Le msg (nextOff + 4)
                let (expectedKind, expectedIface, maxVer) =
                    if name = GLOBAL_COMPOSITOR then (ObjCompositor, "wl_compositor", VER_COMPOSITOR)
                    elif name = GLOBAL_SHM then (ObjShm, "wl_shm", VER_SHM)
                    elif name = GLOBAL_SUBCOMPOSITOR then (ObjSubcompositor, "wl_subcompositor", VER_SUBCOMPOSITOR)
                    elif name = GLOBAL_XDG_WM_BASE then (ObjXdgWmBase, "xdg_wm_base", VER_XDG_WM_BASE)
                    elif name = GLOBAL_SEAT then (ObjSeat, "wl_seat", VER_SEAT)
                    elif name = GLOBAL_OUTPUT then (ObjOutput, "wl_output", VER_OUTPUT)
                    elif name = GLOBAL_DATA_DEVICE_MANAGER then (ObjDataDeviceManager, "wl_data_device_manager", VER_DATA_DEVICE_MANAGER)
                    elif name = GLOBAL_XDG_DECORATION_MANAGER then (ObjXdgDecorationManager, "zxdg_decoration_manager_v1", VER_XDG_DECORATION_MANAGER)
                    elif name = GLOBAL_VIEWPORTER then (ObjViewporter, "wp_viewporter", VER_VIEWPORTER)
                    elif name = GLOBAL_LINUX_DMABUF && srv.DmaBackend.IsSome then
                        (ObjLinuxDmabuf, "zwp_linux_dmabuf_v1", VER_LINUX_DMABUF)
                    else (ObjNone, "", 0u)
                if expectedKind = ObjNone then
                    failProtocol srv objId WL_DISPLAY_ERR_INVALID_OBJECT "registry_unknown_global"
                elif iface <> expectedIface then
                    failProtocol srv objId WL_DISPLAY_ERR_INVALID_OBJECT "registry_interface_mismatch"
                elif ver = 0u || ver > maxVer then
                    failProtocol srv objId WL_DISPLAY_ERR_INVALID_METHOD "registry_bad_version"
                else
                    match allocObj srv newId expectedKind ver with
                    | Error e -> failProtocol srv objId WL_DISPLAY_ERR_INVALID_OBJECT e
                    | Ok () ->
                        if expectedKind = ObjShm then emitShmAdvert srv newId
                        elif expectedKind = ObjSeat then emitSeatAdvert srv newId ver
                        elif expectedKind = ObjOutput then emitOutputAdvert srv newId ver
                        if expectedKind = ObjLinuxDmabuf && not (emitDmabufAdvert srv newId ver) then
                            failProtocol srv newId WL_DISPLAY_ERR_NO_MEMORY "dmabuf_advert_backpressure"
                        else
                            Ok ()

let private handleCompositor (srv: WaylandServer) (objId: uint32) (opcode: uint16) (msg: byte[]) (off: int) (size: int) : Result<unit, string> =
    if opcode = WL_COMPOSITOR_OP_CREATE_SURFACE then
        if size <> 12 then
            failProtocol srv objId WL_DISPLAY_ERR_INVALID_METHOD "create_surface_bad_size"
        else
            let surfId = readU32Le msg (off + 8)
            if srv.SurfaceCount >= MAX_SURFACES then
                failProtocol srv objId WL_DISPLAY_ERR_NO_MEMORY "max_surfaces_exceeded"
            else
                match allocObj srv surfId ObjSurface 4u with
                | Error e -> failProtocol srv objId WL_DISPLAY_ERR_INVALID_OBJECT e
                | Ok () ->
                    if allocSurface srv surfId < 0 then
                        freeObj srv surfId false
                        failProtocol srv objId WL_DISPLAY_ERR_NO_MEMORY "max_surfaces_exceeded"
                    else
                        Ok ()
    elif opcode = WL_COMPOSITOR_OP_CREATE_REGION then
        if size <> 12 then
            failProtocol srv objId WL_DISPLAY_ERR_INVALID_METHOD "create_region_bad_size"
        else
            let regId = readU32Le msg (off + 8)
            match allocObj srv regId ObjRegion 1u with
            | Error e -> failProtocol srv objId WL_DISPLAY_ERR_INVALID_OBJECT e
            | Ok () -> Ok ()
    else
        failProtocol srv objId WL_DISPLAY_ERR_INVALID_METHOD "compositor_unknown_opcode"

let private handleRegion (srv: WaylandServer) (objId: uint32) (opcode: uint16) (size: int) : Result<unit, string> =
    if opcode = WL_REGION_OP_DESTROY && size = 8 then
        freeObj srv objId true
        Ok ()
    elif (opcode = WL_REGION_OP_ADD || opcode = WL_REGION_OP_SUBTRACT) && size = 24 then
        Ok ()
    else
        failProtocol srv objId WL_DISPLAY_ERR_INVALID_METHOD "region_invalid_request"

let private handleSubcompositor (srv: WaylandServer) (objId: uint32) (opcode: uint16) (msg: byte[]) (off: int) (size: int) : Result<unit, string> =
    if opcode = WL_SUBCOMPOSITOR_OP_DESTROY && size = 8 then
        freeObj srv objId true
        Ok ()
    elif opcode = WL_SUBCOMPOSITOR_OP_GET_SUBSURFACE && size = 20 then
        let newId = readU32Le msg (off + 8)
        let surfId = readU32Le msg (off + 12)
        let parentId = readU32Le msg (off + 16)
        if findSurfaceIdx srv surfId < 0 || findSurfaceIdx srv parentId < 0 then
            failProtocol srv objId WL_DISPLAY_ERR_INVALID_OBJECT "subsurface_bad_surface"
        else
            match allocObj srv newId ObjSubsurface 1u with
            | Error e -> failProtocol srv objId WL_DISPLAY_ERR_INVALID_OBJECT e
            | Ok () -> Ok ()
    else
        failProtocol srv objId WL_DISPLAY_ERR_INVALID_METHOD "subcompositor_invalid_request"

let private handleSubsurface (srv: WaylandServer) (objId: uint32) (opcode: uint16) (size: int) : Result<unit, string> =
    if opcode = WL_SUBSURFACE_OP_DESTROY && size = 8 then
        freeObj srv objId true
        Ok ()
    elif opcode = WL_SUBSURFACE_OP_SET_POSITION && size = 16 then
        Ok ()
    elif (opcode = WL_SUBSURFACE_OP_PLACE_ABOVE || opcode = WL_SUBSURFACE_OP_PLACE_BELOW) && size = 12 then
        Ok ()
    elif (opcode = WL_SUBSURFACE_OP_SET_SYNC || opcode = WL_SUBSURFACE_OP_SET_DESYNC) && size = 8 then
        Ok ()
    else
        failProtocol srv objId WL_DISPLAY_ERR_INVALID_METHOD "subsurface_invalid_request"

let private handleShm (srv: WaylandServer) (objId: uint32) (opcode: uint16) (msg: byte[]) (off: int) (size: int) : Result<unit, string> =
    if opcode <> WL_SHM_OP_CREATE_POOL || size <> 16 then
        failProtocol srv objId WL_DISPLAY_ERR_INVALID_METHOD "shm_invalid_request"
    else
        let poolId = readU32Le msg (off + 8)
        let rawSize = readI32Le msg (off + 12)
        if rawSize <= 0 || rawSize > MAX_POOL_BYTES then
            failProtocol srv objId WL_DISPLAY_ERR_INVALID_METHOD "shm_pool_bad_size"
        else
            let existingIdx = findPoolIdx srv poolId
            if existingIdx >= 0 && srv.Pools.[existingIdx].HasCreatePool then
                failProtocol srv objId WL_DISPLAY_ERR_INVALID_OBJECT "shm_pool_already_created"
            elif existingIdx >= 0 && srv.Pools.[existingIdx].HasShmCreate && srv.Pools.[existingIdx].ShmSize <> uint32 rawSize then
                failProtocol srv objId WL_DISPLAY_ERR_INVALID_METHOD "shm_pool_size_mismatch"
            else
                match allocObj srv poolId ObjShmPool 1u with
                | Error e -> failProtocol srv objId WL_DISPLAY_ERR_INVALID_OBJECT e
                | Ok () ->
                    let pidx = allocOrGetPool srv poolId
                    if pidx < 0 then
                        freeObj srv poolId false
                        failProtocol srv objId WL_DISPLAY_ERR_NO_MEMORY "shm_pool_table_full"
                    else
                        let p = srv.Pools.[pidx]
                        p.DeclaredSize <- uint32 rawSize
                        p.HasCreatePool <- true
                        Ok ()

let private handleShmPool (srv: WaylandServer) (objId: uint32) (opcode: uint16) (msg: byte[]) (off: int) (size: int) : Result<unit, string> =
    let pidx = findPoolIdx srv objId
    if pidx < 0 then
        failProtocol srv objId WL_DISPLAY_ERR_INVALID_OBJECT "shm_pool_missing"
    else
        let pool = srv.Pools.[pidx]
        if opcode = WL_SHM_POOL_OP_CREATE_BUFFER then
            if size <> 32 then
                failProtocol srv objId WL_DISPLAY_ERR_INVALID_METHOD "create_buffer_bad_size"
            else
                let bufId = readU32Le msg (off + 8)
                let offset = readI32Le msg (off + 12)
                let width = readI32Le msg (off + 16)
                let height = readI32Le msg (off + 20)
                let stride = readI32Le msg (off + 24)
                let fmt = readU32Le msg (off + 28)
                if fmt <> WL_SHM_FORMAT_ARGB8888 && fmt <> WL_SHM_FORMAT_XRGB8888 then
                    failProtocol srv objId WL_DISPLAY_ERR_INVALID_METHOD "buffer_unsupported_format"
                elif offset < 0 || width <= 0 || height <= 0 || stride <= 0 then
                    failProtocol srv objId WL_DISPLAY_ERR_INVALID_METHOD "buffer_negative_or_zero_dim"
                elif width > MAX_DIMENSION || height > MAX_DIMENSION then
                    failProtocol srv objId WL_DISPLAY_ERR_INVALID_METHOD "buffer_dim_too_large"
                elif int64 stride < int64 width * 4L then
                    failProtocol srv objId WL_DISPLAY_ERR_INVALID_METHOD "buffer_stride_too_small"
                else
                    let span = int64 height * int64 stride
                    let endOff = int64 offset + span
                    let cap = int64 (effectivePoolSize pool)
                    if span <= 0L || endOff > int64 MAX_POOL_BYTES || endOff > cap then
                        failProtocol srv objId WL_DISPLAY_ERR_INVALID_METHOD "buffer_out_of_bounds"
                    else
                        let bidx = allocBufferSlot srv
                        if bidx < 0 then
                            failProtocol srv objId WL_DISPLAY_ERR_NO_MEMORY "buffer_table_full"
                        else
                            match allocObj srv bufId ObjBuffer 1u with
                            | Error e -> failProtocol srv objId WL_DISPLAY_ERR_INVALID_OBJECT e
                            | Ok () ->
                                let b = srv.Buffers.[bidx]
                                b.InUse <- true
                                b.BufferId <- bufId
                                b.PoolId <- objId
                                b.Offset <- offset
                                b.Width <- width
                                b.Height <- height
                                b.Stride <- stride
                                b.Format <- fmt
                                b.Dma <- None
                                b.DmaSerial <- 0L
                                Ok ()
        elif opcode = WL_SHM_POOL_OP_DESTROY && size = 8 then
            pool.HasCreatePool <- false
            maybeReleasePoolLink pool
            freeObj srv objId true
            Ok ()
        elif opcode = WL_SHM_POOL_OP_RESIZE && size = 12 then
            let rawNew = readI32Le msg (off + 8)
            if rawNew <= 0 || rawNew > MAX_POOL_BYTES || uint32 rawNew < pool.DeclaredSize then
                failProtocol srv objId WL_DISPLAY_ERR_INVALID_METHOD "shm_pool_bad_resize"
            else
                pool.DeclaredSize <- uint32 rawNew
                Ok ()
        else
            failProtocol srv objId WL_DISPLAY_ERR_INVALID_METHOD "shm_pool_invalid_request"

let private handleBuffer (srv: WaylandServer) (objId: uint32) (opcode: uint16) (size: int) : Result<unit, string> =
    if opcode = WL_BUFFER_OP_DESTROY && size = 8 then
        freeBuffer srv objId
        freeObj srv objId true
        Ok ()
    else
        failProtocol srv objId WL_DISPLAY_ERR_INVALID_METHOD "buffer_invalid_request"

let private handleLinuxDmabuf (srv: WaylandServer) (objId: uint32) (version: uint32) (opcode: uint16) (msg: byte[]) (off: int) (size: int) : Result<unit, string> =
    if opcode = ZWP_LINUX_DMABUF_OP_DESTROY && size = 8 then
        // Params and buffers made through it outlive it.
        freeObj srv objId true
        Ok ()
    elif opcode = ZWP_LINUX_DMABUF_OP_CREATE_PARAMS && size = 12 then
        let paramsId = readU32Le msg (off + 8)
        let slot = freeDmaParamsSlot srv
        if slot < 0 then
            failProtocol srv objId WL_DISPLAY_ERR_NO_MEMORY "dmabuf_params_table_full"
        else
            match allocObj srv paramsId ObjDmaParams version with
            | Error _ -> failProtocol srv objId WL_DISPLAY_ERR_INVALID_OBJECT "dmabuf_params_bad_id"
            | Ok () ->
                resetDmaParams srv.DmaParams.[slot] paramsId
                Ok ()
    else
        failProtocol srv objId WL_DISPLAY_ERR_INVALID_METHOD "dmabuf_invalid_request"

let private addDmaPlane (srv: WaylandServer) (p: DmaParamsEntry) (msg: byte[]) (off: int) : Result<unit, string> =
    let plane = readU32Le msg (off + 8)
    let offset = readU32Le msg (off + 12)
    let stride = readU32Le msg (off + 16)
    let modifierHi = readU32Le msg (off + 20)
    let modifierLo = readU32Le msg (off + 24)
    let resource = readU32Le msg (off + 28)
    if plane <> 0u then
        failProtocol srv p.ParamsId ZWP_LINUX_BUFFER_PARAMS_ERR_PLANE_IDX "dmabuf_bad_plane"
    elif p.HasPlane then
        failProtocol srv p.ParamsId ZWP_LINUX_BUFFER_PARAMS_ERR_PLANE_SET "dmabuf_plane_already_set"
    elif offset <> 0u then
        failProtocol srv p.ParamsId ZWP_LINUX_BUFFER_PARAMS_ERR_OUT_OF_BOUNDS "dmabuf_bad_offset"
    elif stride = 0u || stride > uint32 (MAX_DMA_WIDTH * 4) || (stride &&& 3u) <> 0u then
        failProtocol srv p.ParamsId ZWP_LINUX_BUFFER_PARAMS_ERR_OUT_OF_BOUNDS "dmabuf_bad_stride"
    elif not ((modifierHi = DRM_FORMAT_MOD_LINEAR_HI && modifierLo = DRM_FORMAT_MOD_LINEAR_LO)
              || (modifierHi = DRM_FORMAT_MOD_INVALID_HI && modifierLo = DRM_FORMAT_MOD_INVALID_LO)) then
        failProtocol srv p.ParamsId ZWP_LINUX_BUFFER_PARAMS_ERR_INVALID_FORMAT "dmabuf_bad_modifier"
    elif resource = 0u then
        failProtocol srv p.ParamsId ZWP_LINUX_BUFFER_PARAMS_ERR_INVALID_WL_BUFFER "dmabuf_bad_resource"
    else
        p.HasPlane <- true
        p.PlaneStride <- stride
        p.PlaneResource <- resource
        Ok ()

let private createDmaBuffer (srv: WaylandServer) (backend: DmaBackend) (p: DmaParamsEntry) (msg: byte[]) (off: int) : Result<unit, string> =
    let bufId = readU32Le msg (off + 8)
    let width = readI32Le msg (off + 12)
    let height = readI32Le msg (off + 16)
    let fourcc = readU32Le msg (off + 20)
    let flags = readU32Le msg (off + 24)
    if not p.HasPlane then
        failProtocol srv p.ParamsId ZWP_LINUX_BUFFER_PARAMS_ERR_INCOMPLETE "dmabuf_params_incomplete"
    elif fourcc <> DRM_FORMAT_ABGR8888 && fourcc <> DRM_FORMAT_XBGR8888 then
        failProtocol srv p.ParamsId ZWP_LINUX_BUFFER_PARAMS_ERR_INVALID_FORMAT "dmabuf_bad_format"
    elif flags <> 0u then
        failProtocol srv p.ParamsId ZWP_LINUX_BUFFER_PARAMS_ERR_INVALID_FORMAT "dmabuf_bad_flags"
    elif width < 1 || height < 1 || width > MAX_DMA_WIDTH || height > MAX_DMA_HEIGHT then
        failProtocol srv p.ParamsId ZWP_LINUX_BUFFER_PARAMS_ERR_INVALID_DIMENSIONS "dmabuf_bad_dimensions"
    elif p.PlaneStride <> uint32 (width * 4) then
        failProtocol srv p.ParamsId ZWP_LINUX_BUFFER_PARAMS_ERR_OUT_OF_BOUNDS "dmabuf_stride_not_tight"
    else
        let bidx = allocBufferSlot srv
        if bidx < 0 then
            failProtocol srv p.ParamsId WL_DISPLAY_ERR_NO_MEMORY "dmabuf_buffer_table_full"
        else
            match allocObj srv bufId ObjBuffer 1u with
            | Error _ -> failProtocol srv p.ParamsId WL_DISPLAY_ERR_INVALID_OBJECT "dmabuf_buffer_bad_id"
            | Ok () ->
                let generation = backend.Query p.PlaneResource width height fourcc
                if generation = 0u then
                    freeObj srv bufId false
                    failProtocol srv p.ParamsId ZWP_LINUX_BUFFER_PARAMS_ERR_INVALID_WL_BUFFER "dmabuf_resource_refused"
                else
                    let imported : DmaBuffer =
                        { Resource = p.PlaneResource
                          Generation = generation
                          Width = width
                          Height = height
                          Fourcc = fourcc }
                    let b = srv.Buffers.[bidx]
                    b.InUse <- true
                    b.BufferId <- bufId
                    b.PoolId <- 0u
                    b.Offset <- 0
                    b.Width <- width
                    b.Height <- height
                    b.Stride <- width * 4
                    b.Format <- fourcc
                    b.Dma <- Some imported
                    b.DmaSerial <- srv.NextDmaSerial
                    srv.NextDmaSerial <- srv.NextDmaSerial + 1L
                    Ok ()

let private handleDmaParams (srv: WaylandServer) (objId: uint32) (version: uint32) (opcode: uint16) (msg: byte[]) (off: int) (size: int) : Result<unit, string> =
    let pidx = findDmaParamsIdx srv objId
    match srv.DmaBackend with
    | Some backend when pidx >= 0 ->
        let p = srv.DmaParams.[pidx]
        if opcode = ZWP_LINUX_BUFFER_PARAMS_OP_DESTROY && size = 8 then
            resetDmaParams p 0u
            freeObj srv objId true
            Ok ()
        elif p.Used then
            failProtocol srv objId ZWP_LINUX_BUFFER_PARAMS_ERR_ALREADY_USED "dmabuf_params_already_used"
        elif opcode = ZWP_LINUX_BUFFER_PARAMS_OP_ADD then
            if size <> ZWP_LINUX_BUFFER_PARAMS_ADD_SIZE then
                failProtocol srv objId WL_DISPLAY_ERR_INVALID_METHOD "dmabuf_add_bad_size"
            else
                addDmaPlane srv p msg off
        elif opcode = ZWP_LINUX_BUFFER_PARAMS_OP_CREATE then
            p.Used <- true
            failProtocol srv objId WL_DISPLAY_ERR_IMPLEMENTATION "dmabuf_async_create_unsupported"
        elif opcode = ZWP_LINUX_BUFFER_PARAMS_OP_CREATE_IMMED && size = 28 then
            // A create consumes the params whether or not it succeeds.
            p.Used <- true
            if version < 2u then
                failProtocol srv objId WL_DISPLAY_ERR_INVALID_METHOD "dmabuf_create_immed_needs_v2"
            else
                createDmaBuffer srv backend p msg off
        else
            failProtocol srv objId WL_DISPLAY_ERR_INVALID_METHOD "dmabuf_params_invalid_request"
    | _ -> failProtocol srv objId WL_DISPLAY_ERR_INVALID_OBJECT "dmabuf_params_missing"

let private handleViewporter (srv: WaylandServer) (objId: uint32) (opcode: uint16) (msg: byte[]) (off: int) (size: int) : Result<unit, string> =
    if opcode = WP_VIEWPORTER_OP_DESTROY && size = 8 then
        freeObj srv objId true
        Ok ()
    elif opcode = WP_VIEWPORTER_OP_GET_VIEWPORT && size = 16 then
        let id = readU32Le msg (off + 8)
        let idx = findSurfaceIdx srv (readU32Le msg (off + 12))
        if idx < 0 then
            failProtocol srv objId WL_DISPLAY_ERR_INVALID_OBJECT "viewport_unknown_surface"
        elif srv.Surfaces.[idx].ViewportId <> 0u then
            failProtocol srv objId WP_VIEWPORTER_ERR_VIEWPORT_EXISTS "viewport_exists"
        else
            match allocObj srv id ObjViewport VER_VIEWPORTER with
            | Error e -> failProtocol srv objId WL_DISPLAY_ERR_INVALID_OBJECT e
            | Ok () ->
                srv.Surfaces.[idx].ViewportId <- id
                Ok ()
    else
        failProtocol srv objId WL_DISPLAY_ERR_INVALID_METHOD "viewporter_invalid_request"

let private setSource (s: SurfaceEntry) (x: int) (y: int) (w: int) (h: int) : unit =
    if s.SrcX <> x || s.SrcY <> y || s.SrcW <> w || s.SrcH <> h then
        s.SrcX <- x
        s.SrcY <- y
        s.SrcW <- w
        s.SrcH <- h
        s.MappingChanged <- true

let private setDestination (s: SurfaceEntry) (w: int) (h: int) : unit =
    if s.DstW <> w || s.DstH <> h then
        s.DstW <- w
        s.DstH <- h
        s.MappingChanged <- true

let private handleViewport (srv: WaylandServer) (objId: uint32) (opcode: uint16) (msg: byte[]) (off: int) (size: int) : Result<unit, string> =
    let mutable idx = 0
    while idx < MAX_SURFACES && srv.Surfaces.[idx].ViewportId <> objId do
        idx <- idx + 1
    if opcode = WP_VIEWPORT_OP_DESTROY && size = 8 then
        if idx < MAX_SURFACES then
            let s = srv.Surfaces.[idx]
            s.ViewportId <- 0u
            setSource s 0 0 0 0
            setDestination s 0 0
        freeObj srv objId true
        Ok ()
    elif idx = MAX_SURFACES then
        failProtocol srv objId WP_VIEWPORT_ERR_NO_SURFACE "viewport_no_surface"
    elif opcode = WP_VIEWPORT_OP_SET_SOURCE && size = 24 then
        let x = readI32Le msg (off + 8)
        let y = readI32Le msg (off + 12)
        let w = readI32Le msg (off + 16)
        let h = readI32Le msg (off + 20)
        if x = -256 && y = -256 && w = -256 && h = -256 then
            setSource srv.Surfaces.[idx] 0 0 0 0
            Ok ()
        elif x < 0 || y < 0 || w <= 0 || h <= 0 then
            failProtocol srv objId WP_VIEWPORT_ERR_BAD_VALUE "viewport_bad_source"
        else
            setSource srv.Surfaces.[idx] x y w h
            Ok ()
    elif opcode = WP_VIEWPORT_OP_SET_DESTINATION && size = 16 then
        let w = readI32Le msg (off + 8)
        let h = readI32Le msg (off + 12)
        if w = -1 && h = -1 then
            setDestination srv.Surfaces.[idx] 0 0
            Ok ()
        elif w <= 0 || h <= 0 || w > MAX_DIMENSION || h > MAX_DIMENSION then
            failProtocol srv objId WP_VIEWPORT_ERR_BAD_VALUE "viewport_bad_destination"
        else
            setDestination srv.Surfaces.[idx] w h
            Ok ()
    else
        failProtocol srv objId WL_DISPLAY_ERR_INVALID_METHOD "viewport_invalid_request"

// Map destination pixel centers to nearest source pixels, retaining the
// 24.8 fractional crop until the final division. Bounds checked at commit.
let private samplePixel (start: int) (span: int) (pos: int) (extent: int) : int =
    (start + int (int64 (2 * pos + 1) * int64 span / int64 (2 * extent))) >>> 8

let private mapFrame (s: SurfaceEntry) (raw: CommittedFrame) (tw: int) (th: int) : CommittedFrame =
    let scale = s.BufferScale
    let sx = s.SrcX * scale
    let sy = s.SrcY * scale
    let sw = if s.SrcW > 0 then s.SrcW * scale else tw * 256
    let sh = if s.SrcH > 0 then s.SrcH * scale else th * 256
    let w = if s.DstW > 0 then s.DstW else sw / (256 * scale)
    let h = if s.DstH > 0 then s.DstH else sh / (256 * scale)
    // xdg window geometry is in surface-local (post-viewport) coordinates.
    let useGeo =
        s.GeoW > 0 && s.GeoH > 0 && s.GeoX >= 0 && s.GeoY >= 0
        && s.GeoX <= w - s.GeoW && s.GeoY <= h - s.GeoH
    let x0 = if useGeo then s.GeoX else 0
    let y0 = if useGeo then s.GeoY else 0
    let fw = if useGeo then s.GeoW else w
    let fh = if useGeo then s.GeoH else h
    let t = s.BufferTransform
    if t = 0 && w = fw && h = fh && fw = raw.Width && fh = raw.Height && sw = fw * 256 && sh = fh * 256 && raw.Offset = 0 then
        raw
    else
        // Surface -> buffer byte strides: horizontal flip, then CCW rotation.
        let stride = raw.Stride
        let right = (raw.Width - 1) * 4
        let bottom = (raw.Height - 1) * stride
        let (origin, dx, dy) =
            if t = 0 then (0, 4, stride)
            elif t = 1 then (bottom, -stride, 4)
            elif t = 2 then (bottom + right, -4, -stride)
            elif t = 3 then (right, stride, -4)
            elif t = 4 then (right, -4, stride)
            elif t = 5 then (0, stride, 4)
            elif t = 6 then (bottom, 4, -stride)
            else (bottom + right, -stride, -4)
        let srcBase = raw.Offset + origin
        let rowBytes = fw * 4
        let pixels = Array.zeroCreate<byte> (rowBytes * fh)
        if dx = 4 && sw = w * 256 then
            let start = srcBase + samplePixel sx sw x0 w * 4
            let mutable y = 0
            while y < fh do
                let row = start + samplePixel sy sh (y0 + y) h * dy
                copyBytes raw.Pixels row pixels (y * rowBytes) rowBytes
                y <- y + 1
        else
            let src = raw.Pixels
            let offsets = Array.zeroCreate<int> fw
            let mutable x = 0
            while x < fw do
                offsets.[x] <- samplePixel sx sw (x0 + x) w * dx
                x <- x + 1
            let mutable y = 0
            while y < fh do
                let row = srcBase + samplePixel sy sh (y0 + y) h * dy
                let dstRow = y * rowBytes
                x <- 0
                while x < fw do
                    let si = row + offsets.[x]
                    let di = dstRow + x * 4
                    pixels.[di]     <- src.[si]
                    pixels.[di + 1] <- src.[si + 1]
                    pixels.[di + 2] <- src.[si + 2]
                    pixels.[di + 3] <- src.[si + 3]
                    x <- x + 1
                y <- y + 1
        { raw with Width = fw; Height = fh; Stride = rowBytes; Pixels = pixels; Offset = 0 }

// Stable while the surface stays mapped; a fresh, never reused value otherwise.
let private mappingGeneration (srv: WaylandServer) (s: SurfaceEntry) : int64 =
    match s.RawFrame with
    | Some mapped -> mapped.Generation
    | None ->
        let next = srv.NextGeneration
        srv.NextGeneration <- next + 1L
        next

let private commitPixels (srv: WaylandServer) (s: SurfaceEntry) (width: int) (height: int)
                         (stride: int) (format: uint32) (src: byte[]) (offset: int) : Result<unit, string> =
    let swapped = s.BufferTransform &&& 1 <> 0
    let tw = if swapped then height else width
    let th = if swapped then width else height
    let scale = s.BufferScale
    if tw % scale <> 0 || th % scale <> 0 then
        failProtocol srv s.SurfaceId 2u "surface_invalid_size"
    elif (int64 s.SrcX + int64 s.SrcW) * int64 scale > int64 tw * 256L
         || (int64 s.SrcY + int64 s.SrcH) * int64 scale > int64 th * 256L then
        failProtocol srv s.ViewportId WP_VIEWPORT_ERR_OUT_OF_BUFFER "viewport_out_of_buffer"
    else
        // Avoid double-copying when mapFrame will produce a transformed/scaled output buffer:
        // only snapshot src upfront on the 1:1 identity path when s.HasPendingBuffer is true.
        let sx = if s.SrcW > 0 then s.SrcX else 0
        let sy = if s.SrcW > 0 then s.SrcY else 0
        let sw = if s.SrcW > 0 then s.SrcW else (tw / scale) * 256
        let sh = if s.SrcW > 0 then s.SrcH else (th / scale) * 256
        let w = if s.DstW > 0 then s.DstW else tw / scale
        let h = if s.DstH > 0 then s.DstH else th / scale
        let useGeo =
            s.GeoW > 0 && s.GeoH > 0 && s.GeoX >= 0 && s.GeoY >= 0
            && s.GeoX <= w - s.GeoW && s.GeoY <= h - s.GeoH
        let fw = if useGeo then s.GeoW else w
        let fh = if useGeo then s.GeoH else h
        let isIdentity =
            s.BufferTransform = 0 && w = fw && h = fh && fw = width && fh = height
            && sw = fw * 256 && sh = fh * 256
        let generation = mappingGeneration srv s
        if not isIdentity then
            // Read directly from (src, offset) inside mapFrame -> single pass, zero intermediate snapshot!
            let rawIn =
                { SurfaceId = s.SurfaceId; Generation = generation; Width = width; Height = height
                  Stride = stride; Format = format; Pixels = src
                  Offset = offset; Title = s.Title; AppId = s.AppId }
            let mapped = mapFrame s rawIn tw th
            // Retain a snapshot for future state-only re-commits only if needed; mapped already owns its Pixels
            s.RawFrame <-
                Some
                    (if s.HasPendingBuffer then
                        let snap = Array.zeroCreate<byte> (height * stride)
                        copyBytes src offset snap 0 snap.Length
                        { rawIn with Pixels = snap; Offset = 0 }
                     else rawIn)
            s.RawIsDma <- false
            enqueueCommitted srv mapped |> ignore
            Ok ()
        else
            let pixels, rawOffset =
                if s.HasPendingBuffer then
                    let snapshot = Array.zeroCreate<byte> (height * stride)
                    copyBytes src offset snapshot 0 snapshot.Length
                    snapshot, 0
                else src, offset
            let raw =
                { SurfaceId = s.SurfaceId; Generation = generation; Width = width; Height = height
                  Stride = stride; Format = format; Pixels = pixels
                  Offset = rawOffset; Title = s.Title; AppId = s.AppId }
            s.RawFrame <- Some raw
            s.RawIsDma <- false
            enqueueCommitted srv (mapFrame s raw tw th) |> ignore
            Ok ()

// Imports are shown whole at 1:1. The geometry rule is the one in mapFrame: a
// rectangle that does not fit the surface is ignored.
let private checkDmaIdentity (srv: WaylandServer) (s: SurfaceEntry) (width: int) (height: int) : Result<unit, string> =
    if s.BufferScale <> 1 then
        failProtocol srv s.SurfaceId WL_DISPLAY_ERR_IMPLEMENTATION "dmabuf_scale_unsupported"
    elif s.BufferTransform <> 0 then
        failProtocol srv s.SurfaceId WL_DISPLAY_ERR_IMPLEMENTATION "dmabuf_transform_unsupported"
    elif s.SrcW > 0 && (s.SrcX <> 0 || s.SrcY <> 0 || s.SrcW <> width * 256 || s.SrcH <> height * 256) then
        failProtocol srv s.SurfaceId WL_DISPLAY_ERR_IMPLEMENTATION "dmabuf_crop_unsupported"
    elif s.DstW > 0 && (s.DstW <> width || s.DstH <> height) then
        failProtocol srv s.SurfaceId WL_DISPLAY_ERR_IMPLEMENTATION "dmabuf_viewport_unsupported"
    elif s.GeoW > 0 && s.GeoH > 0 && s.GeoX >= 0 && s.GeoY >= 0
         && s.GeoX <= width - s.GeoW && s.GeoY <= height - s.GeoH
         && (s.GeoW <> width || s.GeoH <> height) then
        failProtocol srv s.SurfaceId WL_DISPLAY_ERR_IMPLEMENTATION "dmabuf_geometry_unsupported"
    else
        Ok ()

let private commitDma (srv: WaylandServer) (s: SurfaceEntry) (imported: DmaBuffer) : Result<unit, string> =
    // The client must have acked a configure sent to this toplevel role.
    // Unsigned distances stay correct when serials wrap.
    let acked =
        s.FirstConfigureSerial <> 0u && s.LastAckedSerial <> 0u
        && s.LastAckedSerial - s.FirstConfigureSerial <= s.LastConfigureSerial - s.FirstConfigureSerial
    match srv.DmaBackend with
    | None -> failProtocol srv s.SurfaceId WL_DISPLAY_ERR_IMPLEMENTATION "dmabuf_no_backend"
    | Some _ when s.XdgSurfaceId = 0u || s.ToplevelId = 0u || not acked ->
        failProtocol srv s.SurfaceId WL_DISPLAY_ERR_INVALID_OBJECT "dmabuf_requires_configured_toplevel"
    | Some backend ->
        match checkDmaIdentity srv s imported.Width imported.Height with
        | Error e -> Error e
        | Ok () ->
            let generation = mappingGeneration srv s
            if not (backend.Present s.SurfaceId generation s.AppId imported) then
                failProtocol srv s.SurfaceId WL_DISPLAY_ERR_IMPLEMENTATION "dmabuf_present_refused"
            else
                s.RawFrame <-
                    Some { SurfaceId = s.SurfaceId; Generation = generation
                           Width = imported.Width; Height = imported.Height
                           Stride = imported.Width * 4; Format = imported.Fourcc
                           Pixels = Array.zeroCreate<byte> 0; Offset = 0
                           Title = s.Title; AppId = s.AppId }
                s.RawIsDma <- true
                dropQueuedFrames srv s.SurfaceId
                Ok ()

let private commitAttachment (srv: WaylandServer) (s: SurfaceEntry) : Result<unit, string> =
    if s.DstW = 0 && ((s.SrcW ||| s.SrcH) &&& 255) <> 0 then
        failProtocol srv s.ViewportId WP_VIEWPORT_ERR_BAD_SIZE "viewport_bad_size"
    elif not s.HasPendingBuffer then
        match s.RawFrame with
        | Some raw when s.RawIsDma ->
            // The buffer is released, so the captured image must still fit as is.
            if s.MappingChanged then checkDmaIdentity srv s raw.Width raw.Height else Ok ()
        | Some raw when s.MappingChanged ->
            commitPixels srv s raw.Width raw.Height raw.Stride raw.Format raw.Pixels 0
        | _ -> Ok ()
    elif s.PendingBufferId = 0u then
        s.RawFrame <- None
        Ok ()
    else
        let bidx = findBufferIdx srv s.PendingBufferId
        if bidx < 0 then
            failProtocol srv s.SurfaceId WL_DISPLAY_ERR_INVALID_OBJECT
                (if s.PendingDmaSerial <> 0L then "dmabuf_commit_missing_buffer" else "commit_missing_buffer")
        elif srv.Buffers.[bidx].DmaSerial <> s.PendingDmaSerial then
            // The id was recycled since attach, to or from an import.
            failProtocol srv s.SurfaceId WL_DISPLAY_ERR_INVALID_OBJECT "dmabuf_stale_attachment"
        else
            let b = srv.Buffers.[bidx]
            match b.Dma with
            | Some imported -> commitDma srv s imported
            | None ->
                match srv.BorrowPool b.PoolId with
                | None -> failProtocol srv s.SurfaceId WL_DISPLAY_ERR_IMPLEMENTATION "commit_missing_shm_pool"
                | Some poolBytes ->
                    let span = int64 b.Height * int64 b.Stride
                    if b.Offset < 0 || span <= 0L || int64 b.Offset + span > int64 poolBytes.Length then
                        failProtocol srv s.SurfaceId WL_DISPLAY_ERR_INVALID_METHOD "commit_buffer_out_of_bounds"
                    else
                        commitPixels srv s b.Width b.Height b.Stride b.Format poolBytes b.Offset

// Retires every pending frame callback, after a done event if the surface was
// committed. False if any done event could not be queued.
let private retireSurfaceFrameCallbacks (srv: WaylandServer) (s: SurfaceEntry) (committed: bool) : bool =
    let mutable sent = true
    if s.PendingFrameCbCount > 0 then
        if committed then srv.TimestampMs <- srv.TimestampMs + 16u
        let ts = srv.TimestampMs
        let mutable i = 0
        while i < s.PendingFrameCbCount do
            let cbId = s.PendingFrameCbs.[i]
            if committed && not (srv.TrySendEvent (encodeCallbackDone cbId ts)) then sent <- false
            freeObj srv cbId true
            s.PendingFrameCbs.[i] <- 0u
            i <- i + 1
        s.PendingFrameCbCount <- 0
    sent

let private handleSurface (srv: WaylandServer) (objId: uint32) (opcode: uint16) (msg: byte[]) (off: int) (size: int) : Result<unit, string> =
    let sidx = findSurfaceIdx srv objId
    if sidx < 0 then
        failProtocol srv objId WL_DISPLAY_ERR_INVALID_OBJECT "surface_missing"
    else
        let s = srv.Surfaces.[sidx]
        if opcode = WL_SURFACE_OP_DESTROY && size = 8 then
            if s.PopupId <> 0u then
                freePopup srv s.PopupId
            retireSurfaceFrameCallbacks srv s false |> ignore
            freeSurface srv objId
            freeObj srv objId true
            Ok ()
        elif opcode = WL_SURFACE_OP_ATTACH && size = 20 then
            let bufId = readU32Le msg (off + 8)
            let bidx = findBufferIdx srv bufId
            if bufId = 0u then
                s.HasPendingBuffer <- true
                s.PendingBufferId <- 0u
                s.PendingDmaSerial <- 0L
                Ok ()
            elif bidx < 0 then
                failProtocol srv objId WL_DISPLAY_ERR_INVALID_OBJECT "attach_unknown_buffer"
            else
                s.HasPendingBuffer <- true
                s.PendingBufferId <- bufId
                s.PendingDmaSerial <- srv.Buffers.[bidx].DmaSerial
                Ok ()
        elif (opcode = WL_SURFACE_OP_DAMAGE || opcode = WL_SURFACE_OP_DAMAGE_BUFFER) && size = 24 then
            Ok ()
        elif opcode = WL_SURFACE_OP_FRAME && size = 12 then
            let cbId = readU32Le msg (off + 8)
            if s.PendingFrameCbCount >= MAX_PENDING_FRAME_CBS then
                failProtocol srv objId WL_DISPLAY_ERR_NO_MEMORY "too_many_frame_callbacks"
            else
                match allocObj srv cbId ObjCallback 1u with
                | Error e -> failProtocol srv objId WL_DISPLAY_ERR_INVALID_OBJECT e
                | Ok () ->
                    s.PendingFrameCbs.[s.PendingFrameCbCount] <- cbId
                    s.PendingFrameCbCount <- s.PendingFrameCbCount + 1
                    Ok ()
        elif (opcode = WL_SURFACE_OP_SET_OPAQUE_REGION || opcode = WL_SURFACE_OP_SET_INPUT_REGION) && size = 12 then
            let regId = readU32Le msg (off + 8)
            if regId = 0u then
                Ok ()
            else
                let ridx = findObjIdx srv regId
                if ridx >= 0 && srv.Objects.[ridx].Kind = ObjRegion then Ok ()
                else failProtocol srv objId WL_DISPLAY_ERR_INVALID_OBJECT "surface_bad_region"
        elif opcode = WL_SURFACE_OP_SET_BUFFER_TRANSFORM && size = 12 then
            let transform = readI32Le msg (off + 8)
            if transform < 0 || transform > 7 then
                failProtocol srv objId 1u "surface_invalid_transform"
            else
                if transform <> s.BufferTransform then s.MappingChanged <- true
                s.BufferTransform <- transform
                Ok ()
        elif opcode = WL_SURFACE_OP_SET_BUFFER_SCALE && size = 12 then
            let scale = readI32Le msg (off + 8)
            if scale < 1 || scale > 16 then
                failProtocol srv objId WL_DISPLAY_ERR_INVALID_METHOD "surface_bad_scale"
            else
                if scale <> s.BufferScale then s.MappingChanged <- true
                s.BufferScale <- scale
                Ok ()
        elif opcode = WL_SURFACE_OP_COMMIT && size = 8 then
            let wasMapped = s.RawFrame.IsSome
            match commitAttachment srv s with
            | Error e -> Error e
            | Ok () ->
                let imported = s.HasPendingBuffer && s.PendingDmaSerial <> 0L
                let released =
                    not s.HasPendingBuffer || s.PendingBufferId = 0u
                    || srv.TrySendEvent (encodeBufferRelease s.PendingBufferId)
                s.HasPendingBuffer <- false
                s.PendingBufferId <- 0u
                s.PendingDmaSerial <- 0L
                s.MappingChanged <- false
                match s.RawFrame with
                | None when wasMapped ->
                    // This commit unmapped it; the next empty one asks for a configure.
                    s.EmptyCommitConfigured <- false
                | None when not s.EmptyCommitConfigured && s.ToplevelId <> 0u ->
                    s.EmptyCommitConfigured <- true
                    emitToplevelConfigure srv s
                | _ -> ()
                let completed = retireSurfaceFrameCallbacks srv s true
                // A lost release would strand the client's image for good.
                if imported && not (released && completed) then
                    failProtocol srv objId WL_DISPLAY_ERR_NO_MEMORY "dmabuf_event_backpressure"
                else
                    Ok ()
        else
            failProtocol srv objId WL_DISPLAY_ERR_INVALID_METHOD "surface_invalid_request"

let private handleXdgWmBase (srv: WaylandServer) (objId: uint32) (opcode: uint16) (msg: byte[]) (off: int) (size: int) : Result<unit, string> =
    if opcode = XDG_WM_BASE_OP_DESTROY && size = 8 then
        freeObj srv objId true
        Ok ()
    elif opcode = XDG_WM_BASE_OP_CREATE_POSITIONER && size = 12 then
        let posId = readU32Le msg (off + 8)
        match allocObj srv posId ObjXdgPositioner 3u with
        | Error e -> failProtocol srv objId WL_DISPLAY_ERR_INVALID_OBJECT e
        | Ok () ->
            if allocPositioner srv posId < 0 then
                freeObj srv posId false
                failProtocol srv objId WL_DISPLAY_ERR_NO_MEMORY "max_positioners_exceeded"
            else
                Ok ()
    elif opcode = XDG_WM_BASE_OP_GET_XDG_SURFACE && size = 16 then
        let xdgId = readU32Le msg (off + 8)
        let surfId = readU32Le msg (off + 12)
        let sidx = findSurfaceIdx srv surfId
        if sidx < 0 then
            failProtocol srv objId WL_DISPLAY_ERR_INVALID_OBJECT "get_xdg_surface_bad_surface"
        elif srv.Surfaces.[sidx].XdgSurfaceId <> 0u then
            failProtocol srv objId WL_DISPLAY_ERR_INVALID_OBJECT "surface_already_has_xdg"
        else
            match allocObj srv xdgId ObjXdgSurface 2u with
            | Error e -> failProtocol srv objId WL_DISPLAY_ERR_INVALID_OBJECT e
            | Ok () ->
                srv.Surfaces.[sidx].XdgSurfaceId <- xdgId
                Ok ()
    elif opcode = XDG_WM_BASE_OP_PONG && size = 12 then
        srv.LastPongSerial <- readU32Le msg (off + 8)
        Ok ()
    else
        failProtocol srv objId WL_DISPLAY_ERR_INVALID_METHOD "xdg_wm_base_invalid_request"

let private handleXdgPositioner (srv: WaylandServer) (objId: uint32) (opcode: uint16) (msg: byte[]) (off: int) (size: int) : Result<unit, string> =
    let pidx = findPositionerIdx srv objId
    if pidx < 0 then
        failProtocol srv objId WL_DISPLAY_ERR_INVALID_OBJECT "xdg_positioner_missing"
    else
        let p = srv.Positioners.[pidx]
        if opcode = XDG_POSITIONER_OP_DESTROY && size = 8 then
            freePositioner srv objId
            freeObj srv objId true
            Ok ()
        elif opcode = XDG_POSITIONER_OP_SET_SIZE && size = 16 then
            let w = readI32Le msg (off + 8)
            let h = readI32Le msg (off + 12)
            if w <= 0 || h <= 0 || w > MAX_DIMENSION || h > MAX_DIMENSION then
                failProtocol srv objId WL_DISPLAY_ERR_INVALID_METHOD "positioner_bad_size"
            else
                p.SizeW <- w
                p.SizeH <- h
                Ok ()
        elif opcode = XDG_POSITIONER_OP_SET_ANCHOR_RECT && size = 24 then
            let x = readI32Le msg (off + 8)
            let y = readI32Le msg (off + 12)
            let w = readI32Le msg (off + 16)
            let h = readI32Le msg (off + 20)
            if w < 0 || h < 0 || w > MAX_DIMENSION || h > MAX_DIMENSION then
                failProtocol srv objId WL_DISPLAY_ERR_INVALID_METHOD "positioner_bad_anchor_rect"
            else
                p.AnchorX <- x
                p.AnchorY <- y
                p.AnchorW <- w
                p.AnchorH <- h
                Ok ()
        elif opcode = XDG_POSITIONER_OP_SET_ANCHOR && size = 12 then
            p.Anchor <- readU32Le msg (off + 8)
            Ok ()
        elif opcode = XDG_POSITIONER_OP_SET_GRAVITY && size = 12 then
            p.Gravity <- readU32Le msg (off + 8)
            Ok ()
        elif opcode = XDG_POSITIONER_OP_SET_CONSTRAINT_ADJUSTMENT && size = 12 then
            p.ConstraintAdj <- readU32Le msg (off + 8)
            Ok ()
        elif opcode = XDG_POSITIONER_OP_SET_OFFSET && size = 16 then
            p.OffsetX <- readI32Le msg (off + 8)
            p.OffsetY <- readI32Le msg (off + 12)
            Ok ()
        else
            failProtocol srv objId WL_DISPLAY_ERR_INVALID_METHOD "xdg_positioner_invalid_request"

let private handleXdgSurface (srv: WaylandServer) (objId: uint32) (opcode: uint16) (msg: byte[]) (off: int) (size: int) : Result<unit, string> =
    let sidx = findSurfaceByXdg srv objId
    if sidx < 0 then
        failProtocol srv objId WL_DISPLAY_ERR_INVALID_OBJECT "xdg_surface_missing"
    else
        let s = srv.Surfaces.[sidx]
        if opcode = XDG_SURFACE_OP_DESTROY && size = 8 then
            if s.PopupId <> 0u then
                freePopup srv s.PopupId
                s.PopupId <- 0u
            s.XdgSurfaceId <- 0u
            s.FirstConfigureSerial <- 0u
            s.RawFrame <- None
            freeObj srv objId true
            Ok ()
        elif opcode = XDG_SURFACE_OP_GET_TOPLEVEL && size = 12 then
            let tlId = readU32Le msg (off + 8)
            if s.ToplevelId <> 0u then
                failProtocol srv objId WL_DISPLAY_ERR_INVALID_OBJECT "xdg_surface_already_toplevel"
            elif s.PopupId <> 0u then
                failProtocol srv objId WL_DISPLAY_ERR_INVALID_OBJECT "xdg_surface_already_has_role"
            else
                match allocObj srv tlId ObjXdgToplevel 2u with
                | Error e -> failProtocol srv objId WL_DISPLAY_ERR_INVALID_OBJECT e
                | Ok () ->
                    s.ToplevelId <- tlId
                    // Content committed before the role never maps the toplevel.
                    s.RawFrame <- None
                    s.EmptyCommitConfigured <- false
                    emitToplevelConfigure srv s
                    s.FirstConfigureSerial <- s.LastConfigureSerial
                    Ok ()
        elif opcode = XDG_SURFACE_OP_GET_POPUP && size = 20 then
            let popupId = readU32Le msg (off + 8)
            let parentXdgId = readU32Le msg (off + 12)
            let posId = readU32Le msg (off + 16)
            if s.ToplevelId <> 0u || s.PopupId <> 0u then
                failProtocol srv objId WL_DISPLAY_ERR_INVALID_OBJECT "xdg_surface_already_has_role"
            else
                let parentOk =
                    if parentXdgId = 0u then true
                    elif parentXdgId = objId then false
                    else
                        let pobjIdx = findObjIdx srv parentXdgId
                        pobjIdx >= 0 && srv.Objects.[pobjIdx].Kind = ObjXdgSurface && findSurfaceByXdg srv parentXdgId >= 0
                if not parentOk then
                    failProtocol srv objId WL_DISPLAY_ERR_INVALID_OBJECT "get_popup_bad_parent"
                else
                    let posObjIdx = findObjIdx srv posId
                    let posIdx = findPositionerIdx srv posId
                    if posObjIdx < 0 || srv.Objects.[posObjIdx].Kind <> ObjXdgPositioner || posIdx < 0 then
                        failProtocol srv objId WL_DISPLAY_ERR_INVALID_OBJECT "get_popup_bad_positioner"
                    else
                        match allocObj srv popupId ObjXdgPopup 3u with
                        | Error e -> failProtocol srv objId WL_DISPLAY_ERR_INVALID_OBJECT e
                        | Ok () ->
                            let pidx = allocPopup srv popupId objId parentXdgId
                            if pidx < 0 then
                                freeObj srv popupId false
                                failProtocol srv objId WL_DISPLAY_ERR_NO_MEMORY "max_popups_exceeded"
                            else
                                let popup = srv.Popups.[pidx]
                                applyPositionerToPopup srv.Positioners.[posIdx] popup
                                s.PopupId <- popupId
                                emitPopupConfigure srv s popup
                                Ok ()
        elif opcode = XDG_SURFACE_OP_SET_WINDOW_GEOMETRY && size = 24 then
            let x = readI32Le msg (off + 8)
            let y = readI32Le msg (off + 12)
            let w = readI32Le msg (off + 16)
            let h = readI32Le msg (off + 20)
            if w <= 0 || h <= 0 || w > MAX_DIMENSION || h > MAX_DIMENSION then
                failProtocol srv objId WL_DISPLAY_ERR_INVALID_METHOD "xdg_geometry_bad_size"
            else
                if x <> s.GeoX || y <> s.GeoY || w <> s.GeoW || h <> s.GeoH then
                    s.MappingChanged <- true
                s.GeoX <- x
                s.GeoY <- y
                s.GeoW <- w
                s.GeoH <- h
                Ok ()
        elif opcode = XDG_SURFACE_OP_ACK_CONFIGURE && size = 12 then
            s.LastAckedSerial <- readU32Le msg (off + 8)
            Ok ()
        else
            failProtocol srv objId WL_DISPLAY_ERR_INVALID_METHOD "xdg_surface_invalid_request"

let private handleXdgToplevel (srv: WaylandServer) (objId: uint32) (opcode: uint16) (msg: byte[]) (off: int) (size: int) : Result<unit, string> =
    let sidx = findSurfaceByToplevel srv objId
    if sidx < 0 then
        failProtocol srv objId WL_DISPLAY_ERR_INVALID_OBJECT "xdg_toplevel_missing"
    else
        let s = srv.Surfaces.[sidx]
        if opcode = XDG_TOPLEVEL_OP_DESTROY && size = 8 then
            s.ToplevelId <- 0u
            s.FirstConfigureSerial <- 0u
            s.RawFrame <- None
            freeObj srv objId true
            Ok ()
        elif opcode = XDG_TOPLEVEL_OP_SET_TITLE then
            match readWlString msg (off + 8) (off + size) with
            | Error e -> failProtocol srv objId WL_DISPLAY_ERR_INVALID_METHOD e
            | Ok (struct (title, nextOff)) ->
                if nextOff <> off + size then
                    failProtocol srv objId WL_DISPLAY_ERR_INVALID_METHOD "set_title_trailing_bytes"
                else
                    s.Title <- title
                    Ok ()
        elif opcode = XDG_TOPLEVEL_OP_SET_APP_ID then
            match readWlString msg (off + 8) (off + size) with
            | Error e -> failProtocol srv objId WL_DISPLAY_ERR_INVALID_METHOD e
            | Ok (struct (appId, nextOff)) ->
                if nextOff <> off + size then
                    failProtocol srv objId WL_DISPLAY_ERR_INVALID_METHOD "set_app_id_trailing_bytes"
                else
                    s.AppId <- appId
                    Ok ()
        elif opcode = XDG_TOPLEVEL_OP_SET_MIN_SIZE && size = 16 then
            let w = readI32Le msg (off + 8)
            let h = readI32Le msg (off + 12)
            if w < 0 || h < 0 || w > MAX_DIMENSION || h > MAX_DIMENSION then
                failProtocol srv objId WL_DISPLAY_ERR_INVALID_METHOD "set_min_size_invalid"
            else
                s.MinW <- w
                s.MinH <- h
                Ok ()
        elif opcode = XDG_TOPLEVEL_OP_SET_MAX_SIZE && size = 16 then
            let w = readI32Le msg (off + 8)
            let h = readI32Le msg (off + 12)
            if w < 0 || h < 0 || w > MAX_DIMENSION || h > MAX_DIMENSION then
                failProtocol srv objId WL_DISPLAY_ERR_INVALID_METHOD "set_max_size_invalid"
            else
                s.MaxW <- w
                s.MaxH <- h
                Ok ()
        elif opcode = XDG_TOPLEVEL_OP_SET_PARENT
             || opcode = XDG_TOPLEVEL_OP_SHOW_WINDOW_MENU
             || opcode = XDG_TOPLEVEL_OP_MOVE
             || opcode = XDG_TOPLEVEL_OP_RESIZE
             || opcode = XDG_TOPLEVEL_OP_SET_MAXIMIZED
             || opcode = XDG_TOPLEVEL_OP_UNSET_MAXIMIZED
             || opcode = XDG_TOPLEVEL_OP_SET_FULLSCREEN
             || opcode = XDG_TOPLEVEL_OP_UNSET_FULLSCREEN
             || opcode = XDG_TOPLEVEL_OP_SET_MINIMIZED then
            Ok ()
        else
            failProtocol srv objId WL_DISPLAY_ERR_INVALID_METHOD "xdg_toplevel_invalid_request"

let private handleXdgPopup (srv: WaylandServer) (objId: uint32) (opcode: uint16) (msg: byte[]) (off: int) (size: int) : Result<unit, string> =
    let pidx = findPopupIdx srv objId
    if pidx < 0 then
        failProtocol srv objId WL_DISPLAY_ERR_INVALID_OBJECT "xdg_popup_missing"
    else
        let p = srv.Popups.[pidx]
        if opcode = XDG_POPUP_OP_DESTROY && size = 8 then
            let sidx = findSurfaceByXdg srv p.XdgSurfaceId
            if sidx >= 0 && srv.Surfaces.[sidx].PopupId = objId then
                srv.Surfaces.[sidx].PopupId <- 0u
                srv.Surfaces.[sidx].RawFrame <- None
            freePopup srv objId
            freeObj srv objId true
            Ok ()
        elif opcode = XDG_POPUP_OP_GRAB && size = 16 then
            let seatId = readU32Le msg (off + 8)
            let serial = readU32Le msg (off + 12)
            let seatIdx = findObjIdx srv seatId
            if seatIdx < 0 || srv.Objects.[seatIdx].Kind <> ObjSeat then
                failProtocol srv objId WL_DISPLAY_ERR_INVALID_OBJECT "popup_grab_bad_seat"
            else
                p.Grabbed <- true
                p.GrabSeatId <- seatId
                p.GrabSerial <- serial
                Ok ()
        elif opcode = XDG_POPUP_OP_REPOSITION && size = 16 then
            let posId = readU32Le msg (off + 8)
            let token = readU32Le msg (off + 12)
            let posObjIdx = findObjIdx srv posId
            let posIdx = findPositionerIdx srv posId
            if posObjIdx < 0 || srv.Objects.[posObjIdx].Kind <> ObjXdgPositioner || posIdx < 0 then
                failProtocol srv objId WL_DISPLAY_ERR_INVALID_OBJECT "popup_reposition_bad_positioner"
            else
                let sidx = findSurfaceByXdg srv p.XdgSurfaceId
                if sidx < 0 then
                    failProtocol srv objId WL_DISPLAY_ERR_INVALID_OBJECT "xdg_popup_surface_missing"
                else
                    applyPositionerToPopup srv.Positioners.[posIdx] p
                    srv.TrySendEvent (encodeXdgPopupRepositioned objId token) |> ignore
                    emitPopupConfigure srv srv.Surfaces.[sidx] p
                    Ok ()
        else
            failProtocol srv objId WL_DISPLAY_ERR_INVALID_METHOD "xdg_popup_invalid_request"

let private handleXdgDecorationManager (srv: WaylandServer) (objId: uint32) (opcode: uint16) (msg: byte[]) (off: int) (size: int) : Result<unit, string> =
    if opcode = ZXDG_DECORATION_MANAGER_OP_DESTROY && size = 8 then
        freeObj srv objId true
        Ok ()
    elif opcode = ZXDG_DECORATION_MANAGER_OP_GET_TOPLEVEL_DECORATION && size = 16 then
        let newId = readU32Le msg (off + 8)
        let toplevelId = readU32Le msg (off + 12)
        let tlObjIdx = findObjIdx srv toplevelId
        if tlObjIdx < 0 || srv.Objects.[tlObjIdx].Kind <> ObjXdgToplevel || findSurfaceByToplevel srv toplevelId < 0 then
            failProtocol srv objId WL_DISPLAY_ERR_INVALID_OBJECT "decoration_bad_toplevel"
        else
            match allocObj srv newId ObjXdgToplevelDecoration 1u with
            | Error e -> failProtocol srv objId WL_DISPLAY_ERR_INVALID_OBJECT e
            | Ok () ->
                srv.TrySendEvent (encodeXdgToplevelDecorationConfigure newId ZXDG_TOPLEVEL_DECORATION_MODE_SERVER_SIDE) |> ignore
                Ok ()
    else
        failProtocol srv objId WL_DISPLAY_ERR_INVALID_METHOD "xdg_decoration_manager_invalid_request"

let private handleXdgToplevelDecoration (srv: WaylandServer) (objId: uint32) (opcode: uint16) (msg: byte[]) (off: int) (size: int) : Result<unit, string> =
    if opcode = ZXDG_TOPLEVEL_DECORATION_OP_DESTROY && size = 8 then
        freeObj srv objId true
        Ok ()
    elif opcode = ZXDG_TOPLEVEL_DECORATION_OP_SET_MODE && size = 12 then
        let mode = readU32Le msg (off + 8)
        if mode <> ZXDG_TOPLEVEL_DECORATION_MODE_CLIENT_SIDE && mode <> ZXDG_TOPLEVEL_DECORATION_MODE_SERVER_SIDE then
            failProtocol srv objId WL_DISPLAY_ERR_INVALID_METHOD "decoration_bad_mode"
        else
            srv.TrySendEvent (encodeXdgToplevelDecorationConfigure objId ZXDG_TOPLEVEL_DECORATION_MODE_SERVER_SIDE) |> ignore
            Ok ()
    elif opcode = ZXDG_TOPLEVEL_DECORATION_OP_UNSET_MODE && size = 8 then
        srv.TrySendEvent (encodeXdgToplevelDecorationConfigure objId ZXDG_TOPLEVEL_DECORATION_MODE_SERVER_SIDE) |> ignore
        Ok ()
    else
        failProtocol srv objId WL_DISPLAY_ERR_INVALID_METHOD "xdg_toplevel_decoration_invalid_request"

let private handleSeat (srv: WaylandServer) (objId: uint32) version (opcode: uint16) (msg: byte[]) (off: int) (size: int) : Result<unit, string> =
    if opcode = WL_SEAT_OP_GET_POINTER && size = 12 then
        let pid = readU32Le msg (off + 8)
        match allocObj srv pid ObjPointer version with
        | Error e -> failProtocol srv objId WL_DISPLAY_ERR_INVALID_OBJECT e
        | Ok () -> Ok ()
    elif opcode = WL_SEAT_OP_GET_KEYBOARD && size = 12 then
        let kid = readU32Le msg (off + 8)
        match allocObj srv kid ObjKeyboard version with
        | Error e -> failProtocol srv objId WL_DISPLAY_ERR_INVALID_OBJECT e
        | Ok () -> Ok ()
    elif opcode = WL_SEAT_OP_RELEASE && size = 8 then
        freeObj srv objId true
        Ok ()
    else
        failProtocol srv objId WL_DISPLAY_ERR_INVALID_METHOD "seat_invalid_request"

let private handlePointer (srv: WaylandServer) (objId: uint32) (opcode: uint16) (size: int) : Result<unit, string> =
    if opcode = WL_POINTER_OP_SET_CURSOR && size = 24 then
        Ok ()
    elif opcode = WL_POINTER_OP_RELEASE && size = 8 then
        freeObj srv objId true
        Ok ()
    else
        failProtocol srv objId WL_DISPLAY_ERR_INVALID_METHOD "pointer_invalid_request"

let private handleKeyboard (srv: WaylandServer) (objId: uint32) (opcode: uint16) (size: int) : Result<unit, string> =
    if opcode = WL_KEYBOARD_OP_RELEASE && size = 8 then
        freeObj srv objId true
        Ok ()
    else
        failProtocol srv objId WL_DISPLAY_ERR_INVALID_METHOD "keyboard_invalid_request"

let private handleDataDeviceManager (srv: WaylandServer) (objId: uint32) (opcode: uint16) (msg: byte[]) (off: int) (size: int) : Result<unit, string> =
    if opcode = 0us && size = 12 then
        let newId = readU32Le msg (off + 8)
        match allocObj srv newId ObjDataSource 3u with
        | Error e -> failProtocol srv objId WL_DISPLAY_ERR_INVALID_OBJECT e
        | Ok () -> Ok ()
    elif opcode = 1us && size = 16 then
        let newId = readU32Le msg (off + 8)
        match allocObj srv newId ObjDataDevice 3u with
        | Error e -> failProtocol srv objId WL_DISPLAY_ERR_INVALID_OBJECT e
        | Ok () -> Ok ()
    else
        Ok ()

let private handleDataDevice (srv: WaylandServer) (objId: uint32) (opcode: uint16) (size: int) : Result<unit, string> =
    if opcode = 2us && size = 8 then
        freeObj srv objId true
    Ok ()

let private handleDataSource (srv: WaylandServer) (objId: uint32) (opcode: uint16) (size: int) : Result<unit, string> =
    if opcode = 1us && size = 8 then
        freeObj srv objId true
    Ok ()

// ============================================================================
// Incremental request dispatch
// ============================================================================

let private dispatchMessage (srv: WaylandServer) (msg: byte[]) (off: int) (size: int) (objId: uint32) (opcode: uint16) : Result<unit, string> =
    let idx = findObjIdx srv objId
    if idx < 0 then
        failProtocol srv objId WL_DISPLAY_ERR_INVALID_OBJECT "unknown_object"
    else
        match srv.Objects.[idx].Kind with
        | ObjDisplay -> handleDisplay srv opcode msg off size
        | ObjRegistry -> handleRegistry srv objId opcode msg off size
        | ObjCompositor -> handleCompositor srv objId opcode msg off size
        | ObjRegion -> handleRegion srv objId opcode size
        | ObjSubcompositor -> handleSubcompositor srv objId opcode msg off size
        | ObjSubsurface -> handleSubsurface srv objId opcode size
        | ObjShm -> handleShm srv objId opcode msg off size
        | ObjShmPool -> handleShmPool srv objId opcode msg off size
        | ObjBuffer -> handleBuffer srv objId opcode size
        | ObjSurface -> handleSurface srv objId opcode msg off size
        | ObjViewporter -> handleViewporter srv objId opcode msg off size
        | ObjViewport -> handleViewport srv objId opcode msg off size
        | ObjLinuxDmabuf -> handleLinuxDmabuf srv objId srv.Objects.[idx].Version opcode msg off size
        | ObjDmaParams -> handleDmaParams srv objId srv.Objects.[idx].Version opcode msg off size
        | ObjXdgWmBase -> handleXdgWmBase srv objId opcode msg off size
        | ObjXdgPositioner -> handleXdgPositioner srv objId opcode msg off size
        | ObjXdgSurface -> handleXdgSurface srv objId opcode msg off size
        | ObjXdgToplevel -> handleXdgToplevel srv objId opcode msg off size
        | ObjXdgPopup -> handleXdgPopup srv objId opcode msg off size
        | ObjXdgDecorationManager -> handleXdgDecorationManager srv objId opcode msg off size
        | ObjXdgToplevelDecoration -> handleXdgToplevelDecoration srv objId opcode msg off size
        | ObjSeat -> handleSeat srv objId srv.Objects.[idx].Version opcode msg off size
        | ObjPointer -> handlePointer srv objId opcode size
        | ObjKeyboard -> handleKeyboard srv objId opcode size
        | ObjDataDeviceManager -> handleDataDeviceManager srv objId opcode msg off size
        | ObjDataDevice -> handleDataDevice srv objId opcode size
        | ObjDataSource -> handleDataSource srv objId opcode size
        | ObjOutput
        | ObjCallback
        | ObjNone ->
            failProtocol srv objId WL_DISPLAY_ERR_INVALID_METHOD "object_accepts_no_requests"

let private ensureWireCap (srv: WaylandServer) (extra: int) : bool =
    if extra < 0 || extra > MAX_WIRE_BUF_BYTES - srv.WireLen then false
    else
        let needed = srv.WireLen + extra
        if needed > srv.WireBuf.Length then
            let mutable nextLen = srv.WireBuf.Length
            if nextLen < 256 then nextLen <- 256
            while nextLen < needed do
                let doubled = nextLen * 2
                nextLen <- if doubled > nextLen && doubled <= MAX_WIRE_BUF_BYTES then doubled else MAX_WIRE_BUF_BYTES
            let grown = Array.zeroCreate<byte> nextLen
            if srv.WireLen > 0 then
                copyBytes srv.WireBuf 0 grown 0 srv.WireLen
            srv.WireBuf <- grown
        true

let feedWireBytes (srv: WaylandServer) (data: byte[]) : Result<unit, string> =
    if data.Length = 0 then Ok ()
    elif not (ensureWireCap srv data.Length) then
        srv.WireLen <- 0
        failProtocol srv WL_DISPLAY_ID WL_DISPLAY_ERR_NO_MEMORY "wire_buffer_overflow"
    else
        copyBytes data 0 srv.WireBuf srv.WireLen data.Length
        srv.WireLen <- srv.WireLen + data.Length
        let buf = srv.WireBuf
        let total = srv.WireLen
        let mutable pos = 0
        let mutable errOpt : string option = None
        let mutable go = true
        while go && total - pos >= 8 do
            let struct (objId, msgSize, opcode) = readHeader buf pos
            if msgSize < 8 || (msgSize &&& 3) <> 0 || msgSize > MAX_MESSAGE_BYTES then
                errOpt <- Some "wire_bad_message_size"
                failProtocol srv objId WL_DISPLAY_ERR_INVALID_METHOD "wire_bad_message_size" |> ignore
                go <- false
            elif total - pos < msgSize then
                go <- false
            else
                match dispatchMessage srv buf pos msgSize objId opcode with
                | Error e ->
                    errOpt <- Some e
                    go <- false
                | Ok () ->
                    pos <- pos + msgSize
        let rem = total - pos
        if errOpt.IsSome then
            srv.WireLen <- 0
            Error errOpt.Value
        else
            if pos > 0 && rem > 0 then
                copyBytes buf pos buf 0 rem
            srv.WireLen <- rem
            Ok ()

// Backing storage and wl_shm.create_pool may arrive in either order.
let registerPool (srv: WaylandServer) (poolId: uint32) (size: uint32) : Result<unit, string> =
    if poolId = 0u || size = 0u || uint64 size > uint64 MAX_POOL_BYTES then
        failProtocol srv WL_DISPLAY_ID WL_DISPLAY_ERR_INVALID_METHOD "shm_create_invalid"
    else
        let existingIdx = findPoolIdx srv poolId
        if existingIdx >= 0 && srv.Pools.[existingIdx].HasShmCreate then
            failProtocol srv poolId WL_DISPLAY_ERR_INVALID_OBJECT "shm_create_duplicate"
        elif existingIdx >= 0 && srv.Pools.[existingIdx].HasCreatePool && srv.Pools.[existingIdx].DeclaredSize <> size then
            failProtocol srv poolId WL_DISPLAY_ERR_INVALID_METHOD "shm_create_size_mismatch"
        else
            let pidx = allocOrGetPool srv poolId
            if pidx < 0 then
                failProtocol srv WL_DISPLAY_ID WL_DISPLAY_ERR_NO_MEMORY "shm_pool_table_full"
            else
                let p = srv.Pools.[pidx]
                p.ShmSize <- size
                p.HasShmCreate <- true
                Ok ()

let resizePool (srv: WaylandServer) (poolId: uint32) (newSize: uint32) : Result<unit, string> =
    if poolId = 0u || newSize = 0u || uint64 newSize > uint64 MAX_POOL_BYTES then
        failProtocol srv poolId WL_DISPLAY_ERR_INVALID_METHOD "shm_resize_invalid"
    else
        let pidx = findPoolIdx srv poolId
        if pidx < 0 || not srv.Pools.[pidx].HasShmCreate then
            failProtocol srv poolId WL_DISPLAY_ERR_INVALID_OBJECT "shm_resize_missing_pool"
        else
            let p = srv.Pools.[pidx]
            if newSize < p.ShmSize then
                failProtocol srv poolId WL_DISPLAY_ERR_INVALID_METHOD "shm_resize_shrink"
            else
                p.ShmSize <- newSize
                Ok ()

let closePool (srv: WaylandServer) (poolId: uint32) : Result<unit, string> =
    let pidx = findPoolIdx srv poolId
    if pidx >= 0 then
        let p = srv.Pools.[pidx]
        p.HasShmCreate <- false
        p.ShmSize <- 0u
        maybeReleasePoolLink p
    Ok ()
