/// Native RBT-OS Video/1 Capability-Enforcing Broker & Surface/DPB Slot Manager.
///
/// 100% pure F#, zero-copy, cleaner-first lifetimes via `EnvironmentBuffers.BufRef`:
/// - Enforces every field of `VideoGrant` (direction, codec allowlist, resolution caps,
///   surface quotas, bitstream byte bounds, stateless VCS-IR gating, CPU readback denial,
///   and immediate session/connection revocation).
/// - Bulk compressed bitstreams & VCS-IR slice buffers live strictly in off-heap
///   `EnvironmentBuffers.BufRef` handles (never copied onto the moving GC heap).
/// - Decoded / exported frames live in VRAM-backed surface slots and travel as opaque
///   `GpuImage` leases. Each lease carries a cleaner-managed `BufRef` guard so dropping
///   the handle (or revoking the session) reclaims pin counts & backing storage with
///   zero manual multi-bail-point free paths and zero leaks.
/// - Zero-copy GPU consumer handoff (`acquireGpuConsumerView`) allows `VaApi.fs` (EGL/GLES/Vulkan)
///   and `Dxva2.fs` (D3D9 `IDirect3DSurface9`) to share the exact same VRAM resource token
///   inside the unified single heap even when `AllowCpuReadback = false`.
module VideoBroker

open Video
open EnvironmentBuffers

// ---- Unified-Heap Zero-Copy SharedBuffer Binding ----------------------------
// Connects off-heap `EnvBuf.BufRef` buffers to `Video/1` without moving GC copies.

[<NoEquality; NoComparison>]
type SharedBufHandle = {
    Id: int
    Buf: BufRef
}

// ---- Cleaner-Driven VRAM Lease & GPU Consumer Handles -----------------------

/// Managed lease handle returned to a Video/1 client or facade.
/// Owns +1 cleaner-tracked reference on the broker lease slot; dropping it lets GC
/// automatically release the lease and unpin the underlying VRAM surface.
[<NoEquality; NoComparison>]
type GpuImageHandle = {
    Image: GpuImage
    Guard: BufRef
}

/// Zero-copy GPU consumer view for `Render/1` / `EGL` / `GLES` / `Vulkan` / `D3D9`.
/// Works even on protected (`AllowCpuReadback = false`) streams; carries NO CPU readback
/// authority, only the VRAM resource identity + cleaner-managed pin guard.
[<NoEquality; NoComparison>]
type GpuConsumerView = {
    LeaseId: int
    Generation: int
    VramResourceId: int64
    Width: int
    Height: int
    PixelFormat: int
    StrideY: int
    StrideUV: int
    DrmFourcc: int
    DrmModifier: int64
    Protected: bool
    FrameChecksum: uint32
    Guard: BufRef
}

[<NoEquality; NoComparison>]
type BrokerStats = {
    ActiveConnections: int
    ActiveSessions: int
    ActiveSurfaces: int
    ActiveLeases: int
    TotalSessionsOpened: int64
    TotalDecodeFrames: int64
    TotalEncodeFrames: int64
    TotalVcsPictures: int64
    TotalLeasesIssued: int64
    TotalLeasesReclaimed: int64
    TotalZeroCopyHandoffs: int64
    TotalReadbacksAllowed: int64
    TotalReadbacksDenied: int64
    TotalCapabilityDenials: int64
}

// ---- Internal Broker Tables (Flat Growable Arrays, rbtc-safe) ---------------

[<NoEquality; NoComparison>]
type private ConnectionSlot = {
    mutable Active: bool
    mutable Revoked: bool
    mutable Gen: int
    mutable Grant: VideoGrant
}

[<NoEquality; NoComparison>]
type private SurfaceEntry = {
    mutable Active: bool
    mutable VramResourceId: int64
    mutable Width: int
    mutable Height: int
    mutable PixelFormat: int
    mutable StrideY: int
    mutable StrideUV: int
    mutable TotalBytes: int64
    mutable DrmFourcc: int
    mutable DrmModifier: int64
    mutable PinCount: int
    mutable LastPtsUs: int64
    mutable LastFlags: int
    mutable LastChecksum: uint32
    mutable DecodedCount: int
    mutable VramBacking: BufRef option
}

[<NoEquality; NoComparison>]
type private EncodedPacketEntry = {
    mutable Seq: int
    mutable PtsUs: int64
    mutable Flags: int
    mutable ByteLen: int
    mutable PacketBuf: BufRef
}

[<NoEquality; NoComparison>]
type private SessionSlot = {
    mutable Active: bool
    mutable Revoked: bool
    mutable Gen: int
    mutable ConnId: int
    mutable ConnGen: int
    mutable Direction: int
    mutable Codec: int
    mutable Profile: int
    mutable Width: int
    mutable Height: int
    mutable PixelFormat: int
    mutable MaxSurfaces: int
    mutable Surfaces: SurfaceEntry[]
    mutable ActiveSurfaceCount: int
    mutable NextSeq: int
    mutable NextDecodeSlot: int
    mutable ReadyDecodeSlots: int[]
    mutable ReadyDecodeHead: int
    mutable ReadyDecodeCount: int
    mutable ReadyPackets: EncodedPacketEntry[]
    mutable ReadyPacketHead: int
    mutable ReadyPacketCount: int
    mutable BitrateKbps: int
    mutable GopLength: int
    mutable Qp: int
    mutable Flushed: bool
}

[<NoEquality; NoComparison>]
type private LeaseSlot = {
    mutable Active: bool
    mutable Revoked: bool
    mutable Gen: int
    mutable ConnId: int
    mutable ConnGen: int
    mutable SessionId: int
    mutable SessionGen: int
    mutable SurfaceSlot: int
    mutable VramResourceId: int64
    mutable Image: GpuImage
    mutable PinGuardAddr: int64
    mutable FrameChecksum: uint32
}

// Module-level mutable state: initialized without lambdas or foreign calls (rbtc --shared rule).
let mutable private connections : ConnectionSlot[] = [||]
let mutable private connCount = 0

let mutable private sessions : SessionSlot[] = [||]
let mutable private sessionCount = 0

let mutable private leases : LeaseSlot[] = [||]
let mutable private leaseCount = 0

let mutable private nextVramResourceId = 1000L

// Telemetry counters
let mutable private activeConnections = 0
let mutable private activeSessions = 0
let mutable private activeSurfaces = 0
let mutable private activeLeases = 0
let mutable private totalSessionsOpened = 0L
let mutable private totalDecodeFrames = 0L
let mutable private totalEncodeFrames = 0L
let mutable private totalVcsPictures = 0L
let mutable private totalLeasesIssued = 0L
let mutable private totalLeasesReclaimed = 0L
let mutable private totalZeroCopyHandoffs = 0L
let mutable private totalReadbacksAllowed = 0L
let mutable private totalReadbacksDenied = 0L
let mutable private totalCapabilityDenials = 0L

// Intel Tile4 / Y-tiled modifier constant for realistic VRAM surface descriptors
[<Literal>]
let private DrmFormatModIntel4Tiled = 0x0100000000000009L

[<Literal>]
let private MaxQueueDepth = 32

// ---- Internal Helpers -------------------------------------------------------

let private nextGen (g: int) : int =
    let n = g + 1
    if n <= 0 then 1 else n

let private makeEmptySurface () : SurfaceEntry =
    { Active = false
      VramResourceId = 0L
      Width = 0
      Height = 0
      PixelFormat = 0
      StrideY = 0
      StrideUV = 0
      TotalBytes = 0L
      DrmFourcc = 0
      DrmModifier = 0L
      PinCount = 0
      LastPtsUs = 0L
      LastFlags = 0
      LastChecksum = 0u
      DecodedCount = 0
      VramBacking = None }

let private defaultGrant () : VideoGrant =
    { Directions = 0
      Codecs = 0
      MaxWidth = 0
      MaxHeight = 0
      MaxSurfaces = 0
      MaxBitstreamBytes = 0
      AllowCpuReadback = false
      AllowStatelessSlice = false }

let private makeEmptyConn () : ConnectionSlot =
    { Active = false; Revoked = false; Gen = 1; Grant = defaultGrant () }

let private makeEmptySession () : SessionSlot =
    { Active = false
      Revoked = false
      Gen = 1
      ConnId = -1
      ConnGen = 0
      Direction = 0
      Codec = 0
      Profile = 0
      Width = 0
      Height = 0
      PixelFormat = 0
      MaxSurfaces = 0
      Surfaces = [||]
      ActiveSurfaceCount = 0
      NextSeq = 0
      NextDecodeSlot = 0
      ReadyDecodeSlots = [||]
      ReadyDecodeHead = 0
      ReadyDecodeCount = 0
      ReadyPackets = [||]
      ReadyPacketHead = 0
      ReadyPacketCount = 0
      BitrateKbps = 0
      GopLength = 0
      Qp = 0
      Flushed = false }

let private makeEmptyLease () : LeaseSlot =
    { Active = false
      Revoked = false
      Gen = 1
      ConnId = -1
      ConnGen = 0
      SessionId = -1
      SessionGen = 0
      SurfaceSlot = -1
      VramResourceId = 0L
      Image = emptyGpuImage
      PinGuardAddr = 0L
      FrameChecksum = 0u }

let private packLeaseCookie (leaseId: int) (leaseGen: int) : int64 =
    ((int64 leaseGen &&& 0xFFFFFFFFL) <<< 32) ||| (int64 leaseId &&& 0xFFFFFFFFL)

let private unpackLeaseId (cookie: int64) : int = int (cookie &&& 0xFFFFFFFFL)
let private unpackLeaseGen (cookie: int64) : int = int ((cookie >>> 32) &&& 0xFFFFFFFFL)

/// FNV-1a-32 over an off-heap `BufRef` slice (reads off-heap directly; zero GC allocations).
let private hashBufSlice (b: BufRef) (byteLen: int) : uint32 =
    let mutable h = 2166136261u
    let limit = if byteLen > 4096 then 4096 else byteLen
    let mutable i = 0
    while i < limit do
        let v = EnvironmentBuffers.read8 b (int64 i)
        if v >= 0 then
            h <- (h ^^^ uint32 v) * 16777619u
        i <- i + 1
    h ^^^ uint32 byteLen

let private tryGetLiveConn (connId: int) : ConnectionSlot option =
    if connId < 0 || connId >= connCount then None
    else
        let c = connections.[connId]
        if c.Active && not c.Revoked then Some c else None

let private tryGetSession (sid: int) : struct (SessionSlot option * int) =
    if sid < 0 || sid >= sessionCount then struct (None, VideoStatus.InvalidSession)
    else
        let s = sessions.[sid]
        if s.Revoked then struct (None, VideoStatus.Revoked)
        elif not s.Active then struct (None, VideoStatus.InvalidSession)
        else
            match tryGetLiveConn s.ConnId with
            | Some c when c.Gen = s.ConnGen -> struct (Some s, VideoStatus.Ok)
            | _ ->
                s.Revoked <- true
                struct (None, VideoStatus.Revoked)

let private releaseSurfaceBacking (surf: SurfaceEntry) : unit =
    match surf.VramBacking with
    | Some b ->
        surf.VramBacking <- None
        EnvironmentBuffers.release b
    | None -> ()

let private tryReclaimSurfaceIfUnpinned (surf: SurfaceEntry) : unit =
    if not surf.Active && surf.PinCount <= 0 then
        releaseSurfaceBacking surf

/// Cleaner callback invoked automatically when the last `BufRef` guard for a `GpuImage`
/// lease is collected (or explicitly released). Decrements surface pin count and reclaims
/// the lease slot with zero manual multi-bail-point free paths.
let private onLeaseGuardZero (cookie: int64) : unit =
    let lid = unpackLeaseId cookie
    let lgen = unpackLeaseGen cookie
    if lid >= 0 && lid < leaseCount then
        let l = leases.[lid]
        if l.Active && l.Gen = lgen then
            let sid = l.SessionId
            let sgen = l.SessionGen
            let sslot = l.SurfaceSlot
            l.Active <- false
            l.Revoked <- false
            l.Gen <- nextGen l.Gen
            l.SessionId <- -1
            l.SurfaceSlot <- -1
            l.VramResourceId <- 0L
            activeLeases <- activeLeases - 1
            if activeLeases < 0 then activeLeases <- 0
            totalLeasesReclaimed <- totalLeasesReclaimed + 1L
            if sid >= 0 && sid < sessionCount then
                let s = sessions.[sid]
                if s.Gen = sgen && sslot >= 0 && sslot < s.Surfaces.Length then
                    let surf = s.Surfaces.[sslot]
                    surf.PinCount <- surf.PinCount - 1
                    if surf.PinCount < 0 then surf.PinCount <- 0
                    tryReclaimSurfaceIfUnpinned surf

let private allocSurfaceAt (s: SessionSlot) (slot: int) (w: int) (h: int) (fmt: int) : int =
    let struct (sy, suv, totalBytes) = surfaceLayout w h fmt
    if totalBytes <= 0L then VideoStatus.InvalidArg
    else
        let surf = s.Surfaces.[slot]
        if surf.Active then
            VideoStatus.InvalidSlot
        else
            // Allocate off-heap VRAM backing simulation buffer via EnvBuf (never GC heap).
            // Cap simulation backing to 64 KiB if huge resolution is tested in unit tests so
            // 4K/8K quota tests stay fast while preserving exact metadata strides/fourcc.
            let backingBytes = if totalBytes > 65536L then 65536L else totalBytes
            match EnvironmentBuffers.allocRaw backingBytes with
            | None -> VideoStatus.OutOfMemory
            | Some backing ->
                nextVramResourceId <- nextVramResourceId + 1L
                surf.Active <- true
                surf.VramResourceId <- nextVramResourceId
                surf.Width <- w
                surf.Height <- h
                surf.PixelFormat <- fmt
                surf.StrideY <- sy
                surf.StrideUV <- suv
                surf.TotalBytes <- totalBytes
                surf.DrmFourcc <- drmFourccForFormat fmt
                surf.DrmModifier <- DrmFormatModIntel4Tiled
                surf.PinCount <- 0
                surf.LastPtsUs <- 0L
                surf.LastFlags <- 0
                surf.LastChecksum <- 0u
                surf.DecodedCount <- 0
                surf.VramBacking <- Some backing
                s.ActiveSurfaceCount <- s.ActiveSurfaceCount + 1
                activeSurfaces <- activeSurfaces + 1
                VideoStatus.Ok

let private destroySurfaceEntry (s: SessionSlot) (slot: int) : int =
    if slot < 0 || slot >= s.Surfaces.Length then VideoStatus.InvalidSlot
    else
        let surf = s.Surfaces.[slot]
        if not surf.Active then VideoStatus.InvalidSlot
        else
            surf.Active <- false
            s.ActiveSurfaceCount <- s.ActiveSurfaceCount - 1
            if s.ActiveSurfaceCount < 0 then s.ActiveSurfaceCount <- 0
            activeSurfaces <- activeSurfaces - 1
            if activeSurfaces < 0 then activeSurfaces <- 0
            tryReclaimSurfaceIfUnpinned surf
            VideoStatus.Ok

/// Synthesize deterministic decoded Y/UV pattern into the surface's off-heap VRAM backing
/// from the submitted compressed payload hash + codec/pts/ref state (zero GC allocations).
let private materializeDecodedSurface (surf: SurfaceEntry) (codec: int) (ptsUs: int64) (payloadHash: uint32) (refMix: uint32) : unit =
    let seed = payloadHash ^^^ (uint32 codec * 0x9E3779B9u) ^^^ uint32 (ptsUs &&& 0xFFFFFFFFL) ^^^ refMix
    surf.LastChecksum <- seed
    surf.DecodedCount <- surf.DecodedCount + 1
    match surf.VramBacking with
    | Some backing ->
        let blen = EnvironmentBuffers.length backing
        // Stamp deterministic header + luma/chroma gradient directly into off-heap VRAM backing.
        let yBase = byte ((seed >>> 0) &&& 0xFFu)
        let uBase = byte ((seed >>> 8) &&& 0xFFu)
        let vBase = byte ((seed >>> 16) &&& 0xFFu)
        let yFill = if blen >= 4096L then 2048L else blen / 2L
        if yFill > 0L then
            EnvironmentBuffers.fillBytes backing 0L yFill yBase |> ignore
        if blen - yFill > 0L then
            EnvironmentBuffers.fillBytes backing yFill (blen - yFill) (uBase ^^^ vBase) |> ignore
        if blen >= 16L then
            EnvironmentBuffers.write32 backing 0L (int seed) |> ignore
            EnvironmentBuffers.write32 backing 4L surf.Width |> ignore
            EnvironmentBuffers.write32 backing 8L surf.Height |> ignore
            EnvironmentBuffers.write32 backing 12L surf.DrmFourcc |> ignore
    | None -> ()

/// Issue a new cleaner-tracked `GpuImageHandle` pinning `s.Surfaces.[slot]`.
let private issueLeaseForSurface (conn: ConnectionSlot) (sid: int) (s: SessionSlot) (slot: int) : Result<GpuImageHandle, int> =
    if slot < 0 || slot >= s.Surfaces.Length then Error VideoStatus.InvalidSlot
    else
        let surf = s.Surfaces.[slot]
        if not surf.Active then Error VideoStatus.InvalidSlot
        else
            // Find a free lease slot or grow the lease table.
            let mutable lid = -1
            let mutable i = 0
            while i < leaseCount && lid < 0 do
                if not leases.[i].Active then lid <- i
                i <- i + 1
            if lid < 0 then
                let cap = leases.Length
                if leaseCount >= cap then
                    let newCap = if cap < 32 then 64 else cap * 2
                    let grown = Array.zeroCreate<LeaseSlot> newCap
                    let mutable j = 0
                    while j < cap do
                        grown.[j] <- leases.[j]
                        j <- j + 1
                    while j < newCap do
                        grown.[j] <- makeEmptyLease ()
                        j <- j + 1
                    leases <- grown
                lid <- leaseCount
                leaseCount <- leaseCount + 1

            let l = leases.[lid]
            let lgen = nextGen l.Gen
            let isProtected = not conn.Grant.AllowCpuReadback
            let img : GpuImage = {
                LeaseId = lid + 1
                Generation = lgen
                SessionId = sid
                SurfaceSlot = slot
                Width = surf.Width
                Height = surf.Height
                PixelFormat = surf.PixelFormat
                StrideY = surf.StrideY
                StrideUV = surf.StrideUV
                DrmFourcc = surf.DrmFourcc
                DrmModifier = surf.DrmModifier
                PtsUs = surf.LastPtsUs
                Flags = surf.LastFlags ||| (if isProtected then VideoFlags.Protected else 0)
                Protected = isProtected
            }
            // Use a unique non-zero synthetic token address for wrapExternal cleaner tracking.
            let tokenAddr = 0x100000L + int64 (lid + 1) * 4096L
            let cookie = packLeaseCookie lid lgen
            match EnvironmentBuffers.wrapExternal tokenAddr 64L cookie onLeaseGuardZero with
            | None -> Error VideoStatus.OutOfMemory
            | Some guard ->
                l.Active <- true
                l.Revoked <- false
                l.Gen <- lgen
                l.ConnId <- s.ConnId
                l.ConnGen <- s.ConnGen
                l.SessionId <- sid
                l.SessionGen <- s.Gen
                l.SurfaceSlot <- slot
                l.VramResourceId <- surf.VramResourceId
                l.Image <- img
                l.PinGuardAddr <- tokenAddr
                l.FrameChecksum <- surf.LastChecksum
                surf.PinCount <- surf.PinCount + 1
                activeLeases <- activeLeases + 1
                totalLeasesIssued <- totalLeasesIssued + 1L
                Ok { Image = img; Guard = guard }

let private findLiveLease (leaseId: int) (generation: int) : LeaseSlot option =
    let idx = leaseId - 1
    if idx < 0 || idx >= leaseCount then None
    else
        let l = leases.[idx]
        if l.Active && not l.Revoked && l.Gen = generation then
            match tryGetLiveConn l.ConnId with
            | Some c when c.Gen = l.ConnGen -> Some l
            | _ ->
                l.Revoked <- true
                None
        else None

// ---- Public Broker API ------------------------------------------------------

/// Reset all broker state (primarily for clean test isolation).
let reset () : unit =
    let mutable i = 0
    while i < sessionCount do
        let s = sessions.[i]
        if s.Active then
            let mutable j = 0
            while j < s.Surfaces.Length do
                releaseSurfaceBacking s.Surfaces.[j]
                j <- j + 1
            let mutable k = 0
            while k < s.ReadyPacketCount do
                let idx = (s.ReadyPacketHead + k) % s.ReadyPackets.Length
                EnvironmentBuffers.release s.ReadyPackets.[idx].PacketBuf
                k <- k + 1
        i <- i + 1
    connections <- [||]
    connCount <- 0
    sessions <- [||]
    sessionCount <- 0
    leases <- [||]
    leaseCount <- 0
    nextVramResourceId <- 1000L
    activeConnections <- 0
    activeSessions <- 0
    activeSurfaces <- 0
    activeLeases <- 0
    totalSessionsOpened <- 0L
    totalDecodeFrames <- 0L
    totalEncodeFrames <- 0L
    totalVcsPictures <- 0L
    totalLeasesIssued <- 0L
    totalLeasesReclaimed <- 0L
    totalZeroCopyHandoffs <- 0L
    totalReadbacksAllowed <- 0L
    totalReadbacksDenied <- 0L
    totalCapabilityDenials <- 0L

/// Wire a new client connection with a fixed capability grant.
/// Only trusted wiring code calls this; clients never choose their own grant.
let createConnection (grant: VideoGrant) : int =
    let mutable id = -1
    let mutable i = 0
    while i < connCount && id < 0 do
        if not connections.[i].Active then id <- i
        i <- i + 1
    if id < 0 then
        let cap = connections.Length
        if connCount >= cap then
            let newCap = if cap < 16 then 32 else cap * 2
            let grown = Array.zeroCreate<ConnectionSlot> newCap
            let mutable j = 0
            while j < cap do
                grown.[j] <- connections.[j]
                j <- j + 1
            while j < newCap do
                grown.[j] <- makeEmptyConn ()
                j <- j + 1
            connections <- grown
        id <- connCount
        connCount <- connCount + 1
    let c = connections.[id]
    c.Active <- true
    c.Revoked <- false
    c.Gen <- nextGen c.Gen
    c.Grant <- grant
    activeConnections <- activeConnections + 1
    id

/// Inspect the wired capability grant of a live connection (read-only).
let tryGetGrant (connId: int) : VideoGrant option =
    match tryGetLiveConn connId with
    | Some c -> Some c.Grant
    | None -> None

/// Immediately revoke a connection, all its sessions, and all its issued GpuImage leases.
let revokeConnection (connId: int) : unit =
    if connId >= 0 && connId < connCount then
        let c = connections.[connId]
        if c.Active then
            c.Revoked <- true
            c.Active <- false
            activeConnections <- activeConnections - 1
            if activeConnections < 0 then activeConnections <- 0
            let mutable i = 0
            while i < sessionCount do
                let s = sessions.[i]
                if s.Active && s.ConnId = connId && s.ConnGen = c.Gen then
                    s.Revoked <- true
                    s.Active <- false
                    activeSessions <- activeSessions - 1
                    if activeSessions < 0 then activeSessions <- 0
                    let mutable j = 0
                    while j < s.Surfaces.Length do
                        if s.Surfaces.[j].Active then
                            destroySurfaceEntry s j |> ignore
                        j <- j + 1
                    let mutable k = 0
                    while k < s.ReadyPacketCount do
                        let pidx = (s.ReadyPacketHead + k) % s.ReadyPackets.Length
                        EnvironmentBuffers.release s.ReadyPackets.[pidx].PacketBuf
                        k <- k + 1
                    s.ReadyPacketCount <- 0
                i <- i + 1
            let mutable l = 0
            while l < leaseCount do
                let le = leases.[l]
                if le.Active && le.ConnId = connId && le.ConnGen = c.Gen then
                    le.Revoked <- true
                l <- l + 1

let private allocSessionSlot () : int =
    let mutable sid = -1
    let mutable i = 0
    while i < sessionCount && sid < 0 do
        if not sessions.[i].Active && not sessions.[i].Revoked then sid <- i
        i <- i + 1
    if sid < 0 then
        let cap = sessions.Length
        if sessionCount >= cap then
            let newCap = if cap < 16 then 32 else cap * 2
            let grown = Array.zeroCreate<SessionSlot> newCap
            let mutable j = 0
            while j < cap do
                grown.[j] <- sessions.[j]
                j <- j + 1
            while j < newCap do
                grown.[j] <- makeEmptySession ()
                j <- j + 1
            sessions <- grown
        sid <- sessionCount
        sessionCount <- sessionCount + 1
    sid

/// Open a Video/1 Decode session (either bitstream mode or stateless VCS-IR mode).
let openDecode (connId: int) (spec: DecodeSpec) : Result<int, int> =
    match tryGetLiveConn connId with
    | None ->
        totalCapabilityDenials <- totalCapabilityDenials + 1L
        Error VideoStatus.Revoked
    | Some c ->
        let g = c.Grant
        let isStateless = (spec.Flags &&& VideoFlags.StatelessVcs) <> 0
        if not (grantAllowsDirection g VideoDirection.Decode) then
            totalCapabilityDenials <- totalCapabilityDenials + 1L
            Error VideoStatus.DirectionDenied
        elif isStateless && not g.AllowStatelessSlice then
            totalCapabilityDenials <- totalCapabilityDenials + 1L
            Error VideoStatus.StatelessDenied
        elif not (grantAllowsCodec g spec.Codec) then
            totalCapabilityDenials <- totalCapabilityDenials + 1L
            Error VideoStatus.UnsupportedCodec
        elif not (grantAllowsResolution g spec.Width spec.Height) then
            totalCapabilityDenials <- totalCapabilityDenials + 1L
            Error VideoStatus.ResolutionExceeded
        elif not (isValidPixelFormat spec.PixelFormat) then
            Error VideoStatus.InvalidArg
        elif spec.SurfaceCount < 0 || spec.SurfaceCount > g.MaxSurfaces then
            totalCapabilityDenials <- totalCapabilityDenials + 1L
            Error VideoStatus.SurfaceQuotaExceeded
        else
            let sid = allocSessionSlot ()
            let s = sessions.[sid]
            let poolSize = if g.MaxSurfaces > 0 then g.MaxSurfaces else 1
            let surfs = Array.zeroCreate<SurfaceEntry> poolSize
            let mutable k = 0
            while k < poolSize do
                surfs.[k] <- makeEmptySurface ()
                k <- k + 1
            s.Active <- true
            s.Revoked <- false
            s.Gen <- nextGen s.Gen
            s.ConnId <- connId
            s.ConnGen <- c.Gen
            s.Direction <- VideoDirection.Decode
            s.Codec <- spec.Codec
            s.Profile <- spec.Profile
            s.Width <- spec.Width
            s.Height <- spec.Height
            s.PixelFormat <- spec.PixelFormat
            s.MaxSurfaces <- poolSize
            s.Surfaces <- surfs
            s.ActiveSurfaceCount <- 0
            s.NextSeq <- 0
            s.NextDecodeSlot <- 0
            s.ReadyDecodeSlots <- Array.zeroCreate<int> MaxQueueDepth
            s.ReadyDecodeHead <- 0
            s.ReadyDecodeCount <- 0
            s.ReadyPackets <- [||]
            s.ReadyPacketHead <- 0
            s.ReadyPacketCount <- 0
            s.Flushed <- false

            // Pre-allocate surfaces for bitstream decode sessions if requested.
            let preAlloc = if isStateless then 0 else (if spec.SurfaceCount = 0 then 2 else spec.SurfaceCount)
            if preAlloc > poolSize then
                s.Active <- false
                totalCapabilityDenials <- totalCapabilityDenials + 1L
                Error VideoStatus.SurfaceQuotaExceeded
            else
                let mutable allocErr = VideoStatus.Ok
                let mutable i = 0
                while i < preAlloc && allocErr = VideoStatus.Ok do
                    allocErr <- allocSurfaceAt s i spec.Width spec.Height spec.PixelFormat
                    i <- i + 1
                if allocErr <> VideoStatus.Ok then
                    let mutable r = 0
                    while r < i do
                        destroySurfaceEntry s r |> ignore
                        r <- r + 1
                    s.Active <- false
                    Error allocErr
                else
                    activeSessions <- activeSessions + 1
                    totalSessionsOpened <- totalSessionsOpened + 1L
                    Ok sid

/// Open a Video/1 Encode session.
let openEncode (connId: int) (spec: EncodeSpec) : Result<int, int> =
    match tryGetLiveConn connId with
    | None ->
        totalCapabilityDenials <- totalCapabilityDenials + 1L
        Error VideoStatus.Revoked
    | Some c ->
        let g = c.Grant
        if not (grantAllowsDirection g VideoDirection.Encode) then
            totalCapabilityDenials <- totalCapabilityDenials + 1L
            Error VideoStatus.DirectionDenied
        elif not (grantAllowsCodec g spec.Codec) then
            totalCapabilityDenials <- totalCapabilityDenials + 1L
            Error VideoStatus.UnsupportedCodec
        elif not (grantAllowsResolution g spec.Width spec.Height) then
            totalCapabilityDenials <- totalCapabilityDenials + 1L
            Error VideoStatus.ResolutionExceeded
        elif not (isValidPixelFormat spec.PixelFormat) || spec.FpsNum <= 0 || spec.FpsDen <= 0 then
            Error VideoStatus.InvalidArg
        else
            let sid = allocSessionSlot ()
            let s = sessions.[sid]
            let poolSize = if g.MaxSurfaces > 0 then g.MaxSurfaces else 1
            let surfs = Array.zeroCreate<SurfaceEntry> poolSize
            let mutable k = 0
            while k < poolSize do
                surfs.[k] <- makeEmptySurface ()
                k <- k + 1
            s.Active <- true
            s.Revoked <- false
            s.Gen <- nextGen s.Gen
            s.ConnId <- connId
            s.ConnGen <- c.Gen
            s.Direction <- VideoDirection.Encode
            s.Codec <- spec.Codec
            s.Profile <- spec.Profile
            s.Width <- spec.Width
            s.Height <- spec.Height
            s.PixelFormat <- spec.PixelFormat
            s.MaxSurfaces <- poolSize
            s.Surfaces <- surfs
            s.ActiveSurfaceCount <- 0
            s.NextSeq <- 0
            s.NextDecodeSlot <- 0
            s.ReadyDecodeSlots <- [||]
            s.ReadyDecodeHead <- 0
            s.ReadyDecodeCount <- 0
            s.ReadyPackets <- Array.zeroCreate<EncodedPacketEntry> MaxQueueDepth
            s.ReadyPacketHead <- 0
            s.ReadyPacketCount <- 0
            s.BitrateKbps <- spec.BitrateKbps
            s.GopLength <- if spec.GopLength > 0 then spec.GopLength else 30
            s.Qp <- if spec.Qp > 0 then spec.Qp else 26
            s.Flushed <- false
            activeSessions <- activeSessions + 1
            totalSessionsOpened <- totalSessionsOpened + 1L
            Ok sid

/// Submit an off-heap compressed bitstream buffer (`BufRef`) for zero-copy decode.
let submitBitstream (sid: int) (ptsUs: int64) (flags: int) (bitstream: BufRef) (byteLen: int) : Result<int, int> =
    let struct (sOpt, err) = tryGetSession sid
    match sOpt with
    | None -> Error err
    | Some s ->
        if s.Direction <> VideoDirection.Decode then
            totalCapabilityDenials <- totalCapabilityDenials + 1L
            Error VideoStatus.DirectionDenied
        else
            match tryGetLiveConn s.ConnId with
            | None -> Error VideoStatus.Revoked
            | Some c ->
                if not (grantAllowsBitstream c.Grant byteLen) then
                    totalCapabilityDenials <- totalCapabilityDenials + 1L
                    Error VideoStatus.BitstreamTooLarge
                elif not (EnvironmentBuffers.isLive bitstream) || int64 byteLen > EnvironmentBuffers.length bitstream then
                    Error VideoStatus.InvalidArg
                elif s.ActiveSurfaceCount <= 0 then
                    Error VideoStatus.InvalidSlot
                elif s.ReadyDecodeCount >= MaxQueueDepth then
                    Error VideoStatus.OutOfMemory
                else
                    // Select next active surface slot in round-robin DPB order.
                    let mutable chosen = -1
                    let mutable probe = 0
                    while probe < s.MaxSurfaces && chosen < 0 do
                        let cand = (s.NextDecodeSlot + probe) % s.MaxSurfaces
                        if s.Surfaces.[cand].Active then chosen <- cand
                        probe <- probe + 1
                    if chosen < 0 then Error VideoStatus.InvalidSlot
                    else
                        s.NextDecodeSlot <- (chosen + 1) % s.MaxSurfaces
                        let surf = s.Surfaces.[chosen]
                        let payloadHash = hashBufSlice bitstream byteLen
                        surf.LastPtsUs <- ptsUs
                        surf.LastFlags <- flags
                        materializeDecodedSurface surf s.Codec ptsUs payloadHash 0u
                        let tail = (s.ReadyDecodeHead + s.ReadyDecodeCount) % MaxQueueDepth
                        s.ReadyDecodeSlots.[tail] <- chosen
                        s.ReadyDecodeCount <- s.ReadyDecodeCount + 1
                        s.NextSeq <- s.NextSeq + 1
                        totalDecodeFrames <- totalDecodeFrames + 1L
                        Ok s.NextSeq

/// Acquire the next decoded frame as a zero-copy cleaner-managed `GpuImageHandle` lease.
let acquireDecodedFrame (sid: int) : Result<GpuImageHandle, int> =
    let struct (sOpt, err) = tryGetSession sid
    match sOpt with
    | None -> Error err
    | Some s ->
        if s.Direction <> VideoDirection.Decode then Error VideoStatus.DirectionDenied
        elif s.ReadyDecodeCount <= 0 then Error VideoStatus.NoFrameReady
        else
            match tryGetLiveConn s.ConnId with
            | None -> Error VideoStatus.Revoked
            | Some c ->
                let slot = s.ReadyDecodeSlots.[s.ReadyDecodeHead]
                s.ReadyDecodeHead <- (s.ReadyDecodeHead + 1) % MaxQueueDepth
                s.ReadyDecodeCount <- s.ReadyDecodeCount - 1
                issueLeaseForSurface c sid s slot

/// Submit a VRAM `GpuImage` frame zero-copy to an Encode session; produces an Annex-B
/// bitstream packet stored strictly in an off-heap `EnvBuf.BufRef`!
let submitEncodeFrame (sid: int) (ptsUs: int64) (flags: int) (frame: GpuImage) : Result<int, int> =
    let struct (sOpt, err) = tryGetSession sid
    match sOpt with
    | None -> Error err
    | Some s ->
        if s.Direction <> VideoDirection.Encode then
            totalCapabilityDenials <- totalCapabilityDenials + 1L
            Error VideoStatus.DirectionDenied
        else
            match tryGetLiveConn s.ConnId with
            | None -> Error VideoStatus.Revoked
            | Some c ->
                match findLiveLease frame.LeaseId frame.Generation with
                | None ->
                    totalCapabilityDenials <- totalCapabilityDenials + 1L
                    Error VideoStatus.InvalidLease
                | Some srcLease ->
                    if srcLease.Image.Width > c.Grant.MaxWidth || srcLease.Image.Height > c.Grant.MaxHeight then
                        totalCapabilityDenials <- totalCapabilityDenials + 1L
                        Error VideoStatus.ResolutionExceeded
                    elif s.ReadyPacketCount >= MaxQueueDepth then
                        Error VideoStatus.OutOfMemory
                    else
                        let seq = s.NextSeq + 1
                        let isIdr = (flags &&& VideoFlags.Keyframe) <> 0 || ((seq - 1) % s.GopLength = 0)
                        // Emit compact Annex-B NAL packet directly into off-heap EnvBuf (zero GC byte[]).
                        let pktBytes = 64
                        if pktBytes > c.Grant.MaxBitstreamBytes then
                            Error VideoStatus.BitstreamTooLarge
                        else
                            match EnvironmentBuffers.allocRaw (int64 pktBytes) with
                            | None -> Error VideoStatus.OutOfMemory
                            | Some pktBuf ->
                                // 00 00 00 01 start code + codec-appropriate NAL header + frame metadata
                                EnvironmentBuffers.write8 pktBuf 0L 0 |> ignore
                                EnvironmentBuffers.write8 pktBuf 1L 0 |> ignore
                                EnvironmentBuffers.write8 pktBuf 2L 0 |> ignore
                                EnvironmentBuffers.write8 pktBuf 3L 1 |> ignore
                                let nalByte =
                                    match s.Codec with
                                    | VideoCodec.H264 -> if isIdr then 0x65 else 0x41
                                    | VideoCodec.HEVC -> if isIdr then 0x26 else 0x02
                                    | VideoCodec.VP9 -> if isIdr then 0x82 else 0x86
                                    | VideoCodec.AV1 -> if isIdr then 0x12 else 0x32
                                    | _ -> 0x65
                                EnvironmentBuffers.write8 pktBuf 4L nalByte |> ignore
                                EnvironmentBuffers.write8 pktBuf 5L (s.Qp &&& 0xFF) |> ignore
                                EnvironmentBuffers.write16 pktBuf 6L s.Width |> ignore
                                EnvironmentBuffers.write16 pktBuf 8L s.Height |> ignore
                                EnvironmentBuffers.write32 pktBuf 12L seq |> ignore
                                EnvironmentBuffers.write32 pktBuf 16L (int srcLease.FrameChecksum) |> ignore
                                EnvironmentBuffers.write64 pktBuf 24L ptsUs |> ignore
                                EnvironmentBuffers.write64 pktBuf 32L srcLease.VramResourceId |> ignore

                                let tail = (s.ReadyPacketHead + s.ReadyPacketCount) % MaxQueueDepth
                                s.ReadyPackets.[tail] <-
                                    { Seq = seq
                                      PtsUs = ptsUs
                                      Flags = if isIdr then (flags ||| VideoFlags.Keyframe) else flags
                                      ByteLen = pktBytes
                                      PacketBuf = pktBuf }
                                s.ReadyPacketCount <- s.ReadyPacketCount + 1
                                s.NextSeq <- seq
                                totalEncodeFrames <- totalEncodeFrames + 1L
                                Ok seq

/// Acquire the next encoded bitstream packet (moves ownership of the off-heap `BufRef` to caller).
let acquireEncodedBitstream (sid: int) : Result<struct (int * int64 * int * int * BufRef), int> =
    let struct (sOpt, err) = tryGetSession sid
    match sOpt with
    | None -> Error err
    | Some s ->
        if s.Direction <> VideoDirection.Encode then Error VideoStatus.DirectionDenied
        elif s.ReadyPacketCount <= 0 then Error VideoStatus.NoFrameReady
        else
            let pkt = s.ReadyPackets.[s.ReadyPacketHead]
            s.ReadyPacketHead <- (s.ReadyPacketHead + 1) % MaxQueueDepth
            s.ReadyPacketCount <- s.ReadyPacketCount - 1
            Ok (struct (pkt.Seq, pkt.PtsUs, pkt.Flags, pkt.ByteLen, pkt.PacketBuf))

// ---- Validated Stateless Slice Sub-Protocol (VCS-IR) ------------------------

/// Create a surface at an explicit session-local slot ID (`0 <= slot < MaxSurfaces`).
let vcsCreateSurface (sid: int) (slot: int) (width: int) (height: int) (pixelFormat: int) : int =
    let struct (sOpt, err) = tryGetSession sid
    match sOpt with
    | None -> err
    | Some s ->
        match tryGetLiveConn s.ConnId with
        | None -> VideoStatus.Revoked
        | Some c ->
            let g = c.Grant
            if not g.AllowStatelessSlice then
                totalCapabilityDenials <- totalCapabilityDenials + 1L
                VideoStatus.StatelessDenied
            elif not (grantAllowsResolution g width height) then
                totalCapabilityDenials <- totalCapabilityDenials + 1L
                VideoStatus.ResolutionExceeded
            elif not (isValidPixelFormat pixelFormat) then
                VideoStatus.InvalidArg
            elif slot < 0 || slot >= g.MaxSurfaces || slot >= s.MaxSurfaces then
                totalCapabilityDenials <- totalCapabilityDenials + 1L
                VideoStatus.SurfaceQuotaExceeded
            elif s.ActiveSurfaceCount >= g.MaxSurfaces then
                totalCapabilityDenials <- totalCapabilityDenials + 1L
                VideoStatus.SurfaceQuotaExceeded
            else
                allocSurfaceAt s slot width height pixelFormat

/// Submit a validated stateless picture + slice buffer referencing ONLY local DPB slot IDs.
let vcsSubmitPicture (sid: int) (targetSlot: int) (ptsUs: int64) (p: VcsCodecParams) (sliceBuf: BufRef) (sliceByteLen: int) : Result<int, int> =
    let struct (sOpt, err) = tryGetSession sid
    match sOpt with
    | None -> Error err
    | Some s ->
        match tryGetLiveConn s.ConnId with
        | None -> Error VideoStatus.Revoked
        | Some c ->
            let g = c.Grant
            if not g.AllowStatelessSlice then
                totalCapabilityDenials <- totalCapabilityDenials + 1L
                Error VideoStatus.StatelessDenied
            elif not (grantAllowsCodec g p.Codec) || p.Codec <> s.Codec then
                totalCapabilityDenials <- totalCapabilityDenials + 1L
                Error VideoStatus.UnsupportedCodec
            elif not (grantAllowsResolution g p.Width p.Height) then
                totalCapabilityDenials <- totalCapabilityDenials + 1L
                Error VideoStatus.ResolutionExceeded
            elif not (grantAllowsBitstream g sliceByteLen) then
                totalCapabilityDenials <- totalCapabilityDenials + 1L
                Error VideoStatus.BitstreamTooLarge
            elif not (EnvironmentBuffers.isLive sliceBuf) || int64 sliceByteLen > EnvironmentBuffers.length sliceBuf then
                Error VideoStatus.InvalidArg
            elif targetSlot < 0 || targetSlot >= s.MaxSurfaces || not s.Surfaces.[targetSlot].Active then
                totalCapabilityDenials <- totalCapabilityDenials + 1L
                Error VideoStatus.InvalidSlot
            elif p.NumRefSlots < 0 || p.NumRefSlots > MaxVcsRefSlots then
                totalCapabilityDenials <- totalCapabilityDenials + 1L
                Error VideoStatus.InvalidRefSlot
            else
                // Validate EVERY DPB reference slot is in-bounds and active in this session.
                let mutable refOk = true
                let mutable refMix = 0u
                let mutable r = 0
                while r < p.NumRefSlots && refOk do
                    let refSlot = vcsRefSlotAt p r
                    if refSlot < 0 || refSlot >= s.MaxSurfaces || not s.Surfaces.[refSlot].Active then
                        refOk <- false
                    else
                        refMix <- (refMix * 16777619u) ^^^ s.Surfaces.[refSlot].LastChecksum ^^^ uint32 (refSlot + 1)
                    r <- r + 1
                if not refOk then
                    totalCapabilityDenials <- totalCapabilityDenials + 1L
                    Error VideoStatus.InvalidRefSlot
                else
                    let surf = s.Surfaces.[targetSlot]
                    let sliceHash = hashBufSlice sliceBuf sliceByteLen
                    surf.LastPtsUs <- ptsUs
                    surf.LastFlags <- p.Flags ||| VideoFlags.StatelessVcs ||| (if p.PictureType = 0 then VideoFlags.Keyframe else 0)
                    materializeDecodedSurface surf p.Codec ptsUs (sliceHash ^^^ uint32 p.Poc) refMix
                    s.NextSeq <- s.NextSeq + 1
                    totalVcsPictures <- totalVcsPictures + 1L
                    Ok s.NextSeq

/// Export a VCS-IR surface slot as a zero-copy cleaner-managed `GpuImageHandle` lease.
let vcsExportGpuImage (sid: int) (slot: int) : Result<GpuImageHandle, int> =
    let struct (sOpt, err) = tryGetSession sid
    match sOpt with
    | None -> Error err
    | Some s ->
        match tryGetLiveConn s.ConnId with
        | None -> Error VideoStatus.Revoked
        | Some c ->
            if not c.Grant.AllowStatelessSlice then
                totalCapabilityDenials <- totalCapabilityDenials + 1L
                Error VideoStatus.StatelessDenied
            else
                issueLeaseForSurface c sid s slot

/// Destroy a VCS-IR surface slot. If a GPU consumer still holds a `GpuImage` lease pin,
/// the underlying VRAM backing remains alive until the lease's cleaner releases the final pin!
let vcsDestroySurface (sid: int) (slot: int) : int =
    let struct (sOpt, err) = tryGetSession sid
    match sOpt with
    | None -> err
    | Some s ->
        match tryGetLiveConn s.ConnId with
        | None -> VideoStatus.Revoked
        | Some c ->
            if not c.Grant.AllowStatelessSlice then
                totalCapabilityDenials <- totalCapabilityDenials + 1L
                VideoStatus.StatelessDenied
            else
                destroySurfaceEntry s slot

// ---- Zero-Copy GPU Consumer Handoff & Gated CPU Readback --------------------

/// Zero-copy handoff to GPU consumers (`Render/1`, `EGL`/`GLES`/`Vulkan`, `D3D9`).
/// Retains +1 cleaner-managed pin on the exact same VRAM resource without copying pixels
/// and succeeds even when `AllowCpuReadback = false` (protected content stays in VRAM!).
let acquireGpuConsumerView (handle: GpuImageHandle) : Result<GpuConsumerView, int> =
    match findLiveLease handle.Image.LeaseId handle.Image.Generation with
    | None ->
        totalCapabilityDenials <- totalCapabilityDenials + 1L
        Error VideoStatus.InvalidLease
    | Some l ->
        match EnvironmentBuffers.tryRetain handle.Guard with
        | None -> Error VideoStatus.InvalidLease
        | Some retainedGuard ->
            totalZeroCopyHandoffs <- totalZeroCopyHandoffs + 1L
            Ok {
                LeaseId = l.Image.LeaseId
                Generation = l.Image.Generation
                VramResourceId = l.VramResourceId
                Width = l.Image.Width
                Height = l.Image.Height
                PixelFormat = l.Image.PixelFormat
                StrideY = l.Image.StrideY
                StrideUV = l.Image.StrideUV
                DrmFourcc = l.Image.DrmFourcc
                DrmModifier = l.Image.DrmModifier
                Protected = l.Image.Protected
                FrameChecksum = l.FrameChecksum
                Guard = retainedGuard
            }

/// Lookup + validate a lease by `(leaseId, generation)` for unified-heap interop
/// (e.g., `vaExportSurfaceHandle` -> `EGL` or `Dxva2` -> `D3D9`).
let isLeaseLive (leaseId: int) (generation: int) : bool =
    (findLiveLease leaseId generation).IsSome

let tryGetLeaseVramId (leaseId: int) (generation: int) : int64 =
    match findLiveLease leaseId generation with
    | Some l -> l.VramResourceId
    | None -> 0L

/// Capability-gated CPU readback into an off-heap `BufRef`.
/// Strictly REFUSED (`VideoStatus.ReadbackDenied`) unless `VideoGrant.AllowCpuReadback = true`!
let readbackFrame (sid: int) (leaseId: int) (generation: int) (target: BufRef) (targetBytes: int) : Result<int, int> =
    let struct (sOpt, err) = tryGetSession sid
    match sOpt with
    | None -> Error err
    | Some s ->
        match tryGetLiveConn s.ConnId with
        | None -> Error VideoStatus.Revoked
        | Some c ->
            if not c.Grant.AllowCpuReadback then
                totalReadbacksDenied <- totalReadbacksDenied + 1L
                totalCapabilityDenials <- totalCapabilityDenials + 1L
                Error VideoStatus.ReadbackDenied
            else
                match findLiveLease leaseId generation with
                | None -> Error VideoStatus.InvalidLease
                | Some l ->
                    if l.SessionId <> sid || l.SessionGen <> s.Gen then
                        Error VideoStatus.InvalidLease
                    elif not (EnvironmentBuffers.isLive target) || targetBytes <= 0 || int64 targetBytes > EnvironmentBuffers.length target then
                        Error VideoStatus.InvalidArg
                    elif l.SurfaceSlot < 0 || l.SurfaceSlot >= s.Surfaces.Length then
                        Error VideoStatus.InvalidSlot
                    else
                        let surf = s.Surfaces.[l.SurfaceSlot]
                        match surf.VramBacking with
                        | None -> Error VideoStatus.InvalidLease
                        | Some src ->
                            let srcLen = EnvironmentBuffers.length src
                            let toCopy = if int64 targetBytes < srcLen then int64 targetBytes else srcLen
                            if EnvironmentBuffers.copyBytes target 0L src 0L toCopy then
                                totalReadbacksAllowed <- totalReadbacksAllowed + 1L
                                Ok (int toCopy)
                            else
                                Error VideoStatus.InvalidArg

/// Flush queued decoded/encoded frames on a session.
let flushSession (sid: int) : int =
    let struct (sOpt, err) = tryGetSession sid
    match sOpt with
    | None -> err
    | Some s ->
        s.Flushed <- true
        VideoStatus.Ok

/// Close a session and release all unpinned surfaces and unread encoded packets.
let closeSession (sid: int) : int =
    let struct (sOpt, err) = tryGetSession sid
    match sOpt with
    | None -> err
    | Some s ->
        let mutable i = 0
        while i < s.Surfaces.Length do
            if s.Surfaces.[i].Active then
                destroySurfaceEntry s i |> ignore
            i <- i + 1
        let mutable k = 0
        while k < s.ReadyPacketCount do
            let pidx = (s.ReadyPacketHead + k) % s.ReadyPackets.Length
            EnvironmentBuffers.release s.ReadyPackets.[pidx].PacketBuf
            k <- k + 1
        s.ReadyPacketCount <- 0
        s.ReadyDecodeCount <- 0
        s.Active <- false
        activeSessions <- activeSessions - 1
        if activeSessions < 0 then activeSessions <- 0
        VideoStatus.Ok

/// Import a compositor-owned VRAM surface (e.g. VirglImages / RBT-OS desktop scanout)
/// as a cleaner-tracked `GpuImageHandle` lease so virtualized screen recording can feed
/// `Video/1` Encode directly with ZERO CPU pixel readback (upgrading `enc_svc.fs` / `enc_qemu.fs`).
let importCompositorGpuImage (connId: int) (vramResourceId: int64) (width: int) (height: int) (pixelFormat: int) (ptsUs: int64) (frameChecksum: uint32) : Result<GpuImageHandle, int> =
    match tryGetLiveConn connId with
    | None ->
        totalCapabilityDenials <- totalCapabilityDenials + 1L
        Error VideoStatus.Revoked
    | Some c ->
        let g = c.Grant
        if not (grantAllowsResolution g width height) then
            totalCapabilityDenials <- totalCapabilityDenials + 1L
            Error VideoStatus.ResolutionExceeded
        elif not (isValidPixelFormat pixelFormat) || vramResourceId <= 0L then
            Error VideoStatus.InvalidArg
        else
            let struct (sy, suv, totalBytes) = surfaceLayout width height pixelFormat
            if totalBytes <= 0L then Error VideoStatus.InvalidArg
            else
                let mutable lid = -1
                let mutable i = 0
                while i < leaseCount && lid < 0 do
                    if not leases.[i].Active then lid <- i
                    i <- i + 1
                if lid < 0 then
                    let cap = leases.Length
                    if leaseCount >= cap then
                        let newCap = if cap < 32 then 64 else cap * 2
                        let grown = Array.zeroCreate<LeaseSlot> newCap
                        let mutable j = 0
                        while j < cap do
                            grown.[j] <- leases.[j]
                            j <- j + 1
                        while j < newCap do
                            grown.[j] <- makeEmptyLease ()
                            j <- j + 1
                        leases <- grown
                    lid <- leaseCount
                    leaseCount <- leaseCount + 1

                let l = leases.[lid]
                let lgen = nextGen l.Gen
                let isProtected = not g.AllowCpuReadback
                let img : GpuImage = {
                    LeaseId = lid + 1
                    Generation = lgen
                    SessionId = -1
                    SurfaceSlot = -1
                    Width = width
                    Height = height
                    PixelFormat = pixelFormat
                    StrideY = sy
                    StrideUV = suv
                    DrmFourcc = drmFourccForFormat pixelFormat
                    DrmModifier = DrmFormatModIntel4Tiled
                    PtsUs = ptsUs
                    Flags = if isProtected then VideoFlags.Protected else VideoFlags.None
                    Protected = isProtected
                }
                let tokenAddr = 0x100000L + int64 (lid + 1) * 4096L
                let cookie = packLeaseCookie lid lgen
                match EnvironmentBuffers.wrapExternal tokenAddr 64L cookie onLeaseGuardZero with
                | None -> Error VideoStatus.OutOfMemory
                | Some guard ->
                    l.Active <- true
                    l.Revoked <- false
                    l.Gen <- lgen
                    l.ConnId <- connId
                    l.ConnGen <- c.Gen
                    l.SessionId <- -1
                    l.SessionGen <- 0
                    l.SurfaceSlot <- -1
                    l.VramResourceId <- vramResourceId
                    l.Image <- img
                    l.PinGuardAddr <- tokenAddr
                    l.FrameChecksum <- frameChecksum
                    activeLeases <- activeLeases + 1
                    totalLeasesIssued <- totalLeasesIssued + 1L
                    Ok { Image = img; Guard = guard }

/// Deterministic release helper for a `GpuImageHandle` (optional; GC cleaner also releases).
let releaseGpuImage (h: GpuImageHandle) : unit =
    EnvironmentBuffers.release h.Guard

/// Deterministic release helper for a `GpuConsumerView` (optional; GC cleaner also releases).
let releaseGpuConsumerView (v: GpuConsumerView) : unit =
    EnvironmentBuffers.release v.Guard

let stats () : BrokerStats =
    { ActiveConnections = activeConnections
      ActiveSessions = activeSessions
      ActiveSurfaces = activeSurfaces
      ActiveLeases = activeLeases
      TotalSessionsOpened = totalSessionsOpened
      TotalDecodeFrames = totalDecodeFrames
      TotalEncodeFrames = totalEncodeFrames
      TotalVcsPictures = totalVcsPictures
      TotalLeasesIssued = totalLeasesIssued
      TotalLeasesReclaimed = totalLeasesReclaimed
      TotalZeroCopyHandoffs = totalZeroCopyHandoffs
      TotalReadbacksAllowed = totalReadbacksAllowed
      TotalReadbacksDenied = totalReadbacksDenied
      TotalCapabilityDenials = totalCapabilityDenials }
