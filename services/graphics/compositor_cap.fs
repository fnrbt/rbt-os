module CompositorCap

// ============================================================================
// Unified Capability-Based Compositor & Surface Authority
// (services/graphics/compositor_cap.fs).
//
// Built strictly on lib/protocols/Graphics.protocol.fs + os/mem_region_cap.fs:
//   - CompositorCap: attenuable policy { MaxSurfaces; MaxPixels; ForcedBadge;
//     AllowOverlays; Revoke } minting revocation-backed SurfaceCap handles.
//   - SurfaceCap: zero-copy Commit(buf: MemRegionCap, fmt, w, h, stride,
//     damage, acquireFence) + SetMeta + typed SurfaceEvent stream
//     (Configure, Pointer, Key, Touch, FrameDone, CloseRequested).
//   - NestedCompositor: ordinary F# recursive compositor consuming 1 outer
//     SurfaceCap and serving an attenuated CompositorCap with enforced
//     ForcedBadge, zero-copy MemRegionCap pass-through, input routing, and
//     cascading revocation.
//
// Architectural invariants (os/ARCHITECTURE.md):
//   - ZERO ambient authority, ZERO global mutable state, ZERO [<NoAlloc>].
//   - All bulk pixels stay strictly off-heap in MemRegionCap (0 pixel copies).
//   - Strictly monotonic attenuation on CompositorCap & cascading revocation.
//   - Compiles cleanly under both rbtc --kernel and dotnet fsi --define:HOST_TEST.
// ============================================================================

open MemRegionCap
open Graphics

// ============================================================================
// Surface Format, Geometry, Fence, Metadata & Typed Event DUs
// ============================================================================

type PixelFormat =
    | Bgra8888
    | Bgrx8888
    | Rgba8888
    | Rgbx8888
    | Argb8888
    | Xrgb8888

let bytesPerPixel (fmt: PixelFormat) : int =
    match fmt with
    | Bgra8888 | Bgrx8888 | Rgba8888 | Rgbx8888 | Argb8888 | Xrgb8888 -> 4

// Standard DRM fourcc codes
[<Literal>]
let DRM_FOURCC_ARGB8888 = 0x34325241u // AR24
[<Literal>]
let DRM_FOURCC_XRGB8888 = 0x34325258u // XR24
[<Literal>]
let DRM_FOURCC_ABGR8888 = 0x34324241u // AB24
[<Literal>]
let DRM_FOURCC_XBGR8888 = 0x34324258u // XB24
[<Literal>]
let DRM_FOURCC_BGRA8888 = 0x34324142u // BA24
[<Literal>]
let DRM_FOURCC_RGBA8888 = 0x34324152u // RA24

let formatOfDrmFourcc (fourcc: uint32) : PixelFormat option =
    if fourcc = DRM_FOURCC_ARGB8888 then Some Argb8888
    elif fourcc = DRM_FOURCC_XRGB8888 then Some Xrgb8888
    elif fourcc = DRM_FOURCC_ABGR8888 then Some Rgba8888
    elif fourcc = DRM_FOURCC_XBGR8888 then Some Rgbx8888
    elif fourcc = DRM_FOURCC_BGRA8888 then Some Bgra8888
    elif fourcc = DRM_FOURCC_RGBA8888 then Some Rgba8888
    else None

let formatOfWaylandShm (shmFmt: uint32) : PixelFormat option =
    if shmFmt = 0u then Some Argb8888
    elif shmFmt = 1u then Some Xrgb8888
    else None

let formatToDrmFourcc (fmt: PixelFormat) : uint32 =
    match fmt with
    | Argb8888 -> DRM_FOURCC_ARGB8888
    | Xrgb8888 -> DRM_FOURCC_XRGB8888
    | Rgba8888 -> DRM_FOURCC_ABGR8888
    | Rgbx8888 -> DRM_FOURCC_XBGR8888
    | Bgra8888 -> DRM_FOURCC_BGRA8888
    | Bgrx8888 -> DRM_FOURCC_XRGB8888

type DamageRect = {
    X: int
    Y: int
    W: int
    H: int
}

let fullDamage (w: int) (h: int) : DamageRect =
    { X = 0; Y = 0; W = w; H = h }

type AcquireFence =
    | Immediate
    | FenceToken of id: uint64 * isSignaled: (unit -> bool)

let isFenceReady (fence: AcquireFence) : bool =
    match fence with
    | Immediate -> true
    | FenceToken (_, checkFn) -> checkFn ()

type SurfaceMeta = {
    Title: string
    AppId: string
    X: int
    Y: int
    MinW: int
    MinH: int
    MaxW: int
    MaxH: int
    Visible: bool
    Overlay: bool
}

let defaultSurfaceMeta : SurfaceMeta = {
    Title = ""
    AppId = ""
    X = 0
    Y = 0
    MinW = 0
    MinH = 0
    MaxW = 0
    MaxH = 0
    Visible = true
    Overlay = false
}

type SurfaceEvent =
    | Configure of serial: uint32 * width: int * height: int * activated: bool
    | Pointer of x: int * y: int * buttons: uint32 * timeMs: uint32
    | Key of keycode: uint32 * pressed: bool * mods: uint32 * timeMs: uint32
    | Touch of slot: int * x: int * y: int * down: bool * timeMs: uint32
    | FrameDone of timestampMs: uint32
    | CloseRequested

type CompositorError =
    | Revoked
    | SurfaceLimitExceeded
    | PixelLimitExceeded
    | OverlayDenied
    | InvalidBuffer
    | BufferRightsDenied
    | NonMonotonicAttenuation
    | InvalidGeometry
    | FenceNotReady
    | SurfaceClosed

type CompositorResult<'T> =
    | Ok of 'T
    | Err of CompositorError

// ============================================================================
// Attenuable Compositor Policy & Committed Frame Record
// ============================================================================

type CompositorPolicy = {
    MaxSurfaces: int
    MaxPixels: int64
    ForcedBadge: string option
    AllowOverlays: bool
}

let private startsWithPrefix (s: string) (prefix: string) : bool =
    if s.Length < prefix.Length then false
    else
        let mutable eq = true
        let mutable i = 0
        while eq && i < prefix.Length do
            if s.[i] <> prefix.[i] then eq <- false
            i <- i + 1
        eq

/// Check that `childBadge` monotonically preserves `parentBadge`:
///   - None -> None or Some anything is valid
///   - Some p -> None is rejected; Some c requires c = p or c starts with (p + "/")
let badgeIsMonotonic (parentBadge: string option) (childBadge: string option) : bool =
    match parentBadge, childBadge with
    | None, _ -> true
    | Some _, None -> false
    | Some p, Some c ->
        if p.Length = 0 then true
        elif c = p then true
        else startsWithPrefix c (p + "/")

let policyIsMonotonic (parent: CompositorPolicy) (child: CompositorPolicy) : bool =
    child.MaxSurfaces >= 0
    && child.MaxSurfaces <= parent.MaxSurfaces
    && child.MaxPixels >= 0L
    && child.MaxPixels <= parent.MaxPixels
    && (not child.AllowOverlays || parent.AllowOverlays)
    && badgeIsMonotonic parent.ForcedBadge child.ForcedBadge

type CommittedSurfaceFrame = {
    SurfaceId: int64
    Generation: int64
    Serial: uint64
    Buffer: MemRegionCap
    Format: PixelFormat
    Width: int
    Height: int
    Stride: int
    Damage: DamageRect
    AcquireFence: AcquireFence
    EffectiveBadge: string option
    Meta: SurfaceMeta
}

// ============================================================================
// SurfaceCap & Host Control Handle + CompositorCap Hierarchy
// ============================================================================

type SurfaceState = {
    Id: int64
    Generation: int64
    Policy: CompositorPolicy
    RevNode: RevocationNode
    mutable Closed: bool
    mutable CommitSerial: uint64
    mutable Meta: SurfaceMeta
    mutable CurrentFrame: CommittedSurfaceFrame option
    PendingEvents: ResizeArray<SurfaceEvent>
    EventSubscribers: ResizeArray<SurfaceEvent -> unit>
    OnCommit: CommittedSurfaceFrame -> unit
    OnClose: SurfaceState -> unit
    MaxEventQueue: int
}

type SurfaceCap = {
    State: SurfaceState
}

/// Host-side endpoint for delivering input/configure events and inspecting
/// committed zero-copy frames. Kept separate from SurfaceCap so clients cannot
/// forge input or configure events.
type SurfaceHostHandle = {
    State: SurfaceState
}

type CompositorCap = {
    Id: int64
    Policy: CompositorPolicy
    Parent: CompositorCap option
    RevNode: RevocationNode
    Revoke: unit -> unit
    mutable ActiveSurfaces: int
    mutable TotalCommits: int64
    mutable ZeroCopyCommits: int64
    Surfaces: ResizeArray<SurfaceState>
    OnCommit: CommittedSurfaceFrame -> unit
    OnSurfaceClosed: int64 -> unit
    NextIdRef: int64 array
}

let isCompositorLive (cap: CompositorCap) : bool =
    isNodeLive cap.RevNode

let isSurfaceLive (surf: SurfaceCap) : bool =
    not surf.State.Closed && isNodeLive surf.State.RevNode

let surfaceId (surf: SurfaceCap) : int64 =
    surf.State.Id

let surfaceGeneration (surf: SurfaceCap) : int64 =
    surf.State.Generation

let surfaceEffectiveBadge (surf: SurfaceCap) : string option =
    surf.State.Policy.ForcedBadge

let surfaceMeta (surf: SurfaceCap) : SurfaceMeta =
    surf.State.Meta

let surfaceCurrentFrame (host: SurfaceHostHandle) : CommittedSurfaceFrame option =
    host.State.CurrentFrame

let private nextCompId (cap: CompositorCap) : int64 =
    let id = cap.NextIdRef.[0]
    cap.NextIdRef.[0] <- id + 1L
    id

let rec private checkSurfaceLimitChain (cap: CompositorCap) : CompositorResult<unit> =
    if not (isCompositorLive cap) then Err Revoked
    elif cap.ActiveSurfaces >= cap.Policy.MaxSurfaces then Err SurfaceLimitExceeded
    else
        match cap.Parent with
        | None -> Ok ()
        | Some p -> checkSurfaceLimitChain p

let rec private incSurfaceChain (cap: CompositorCap) : unit =
    cap.ActiveSurfaces <- cap.ActiveSurfaces + 1
    match cap.Parent with
    | None -> ()
    | Some p -> incSurfaceChain p

let rec private decSurfaceChain (cap: CompositorCap) : unit =
    if cap.ActiveSurfaces > 0 then
        cap.ActiveSurfaces <- cap.ActiveSurfaces - 1
    match cap.Parent with
    | None -> ()
    | Some p -> decSurfaceChain p

let rec private recordCommitChain (cap: CompositorCap) (zeroCopy: bool) : unit =
    cap.TotalCommits <- cap.TotalCommits + 1L
    if zeroCopy then cap.ZeroCopyCommits <- cap.ZeroCopyCommits + 1L
    match cap.Parent with
    | None -> ()
    | Some p -> recordCommitChain p zeroCopy

/// Create a root CompositorCap backed by an explicit revocation root and host
/// commit/close sinks (zero ambient globals).
let createRootCompositor
    (policy: CompositorPolicy)
    (onCommit: CommittedSurfaceFrame -> unit)
    (onSurfaceClosed: int64 -> unit)
    : CompositorResult<CompositorCap> =
    if policy.MaxSurfaces < 0 || policy.MaxPixels < 0L then Err InvalidGeometry
    else
        let rev = createRootRevocation ()
        Ok {
            Id = 1L
            Policy = policy
            Parent = None
            RevNode = rev
            Revoke = fun () -> revokeNode rev
            ActiveSurfaces = 0
            TotalCommits = 0L
            ZeroCopyCommits = 0L
            Surfaces = ResizeArray<SurfaceState>()
            OnCommit = onCommit
            OnSurfaceClosed = onSurfaceClosed
            NextIdRef = [| 2L |]
        }

/// Strictly monotonic attenuation of a CompositorCap.
/// Rejects widening MaxSurfaces, MaxPixels, AllowOverlays, or dropping/forging ForcedBadge.
/// Revoking `parent` atomically revokes every attenuated child and all minted surfaces.
let attenuateCompositor
    (parent: CompositorCap)
    (subPolicy: CompositorPolicy)
    : CompositorResult<CompositorCap> =
    if not (isCompositorLive parent) then Err Revoked
    elif not (policyIsMonotonic parent.Policy subPolicy) then Err NonMonotonicAttenuation
    else
        match deriveRevocationChild parent.RevNode with
        | MemResult.Err _ -> Err Revoked
        | MemResult.Ok childRev ->
            Ok {
                Id = nextCompId parent
                Policy = subPolicy
                Parent = Some parent
                RevNode = childRev
                Revoke = fun () -> revokeNode childRev
                ActiveSurfaces = 0
                TotalCommits = 0L
                ZeroCopyCommits = 0L
                Surfaces = ResizeArray<SurfaceState>()
                OnCommit = parent.OnCommit
                OnSurfaceClosed = parent.OnSurfaceClosed
                NextIdRef = parent.NextIdRef
            }

/// Revoke a CompositorCap and cascade teardown across every child compositor
/// and minted SurfaceCap deterministically with 0 leaked refs.
let revokeCompositor (cap: CompositorCap) : unit =
    cap.Revoke ()

let private closeSurfaceState (st: SurfaceState) : unit =
    if not st.Closed then
        st.Closed <- true
        match st.CurrentFrame with
        | Some frame ->
            st.CurrentFrame <- None
            MemRegionCap.release frame.Buffer
        | None -> ()
        st.PendingEvents.Clear ()
        st.EventSubscribers.Clear ()
        st.OnClose st

/// Mint a revocation-backed SurfaceCap + SurfaceHostHandle from a live CompositorCap.
let createSurface (cap: CompositorCap) : CompositorResult<SurfaceCap * SurfaceHostHandle> =
    match checkSurfaceLimitChain cap with
    | Err e -> Err e
    | Ok () ->
        match deriveRevocationChild cap.RevNode with
        | MemResult.Err _ -> Err Revoked
        | MemResult.Ok surfRev ->
            let sid = nextCompId cap
            let onClose (st: SurfaceState) =
                decSurfaceChain cap
                let mutable idx = -1
                let mutable i = 0
                while i < cap.Surfaces.Count && idx < 0 do
                    if cap.Surfaces.[i].Id = st.Id then idx <- i
                    i <- i + 1
                if idx >= 0 then cap.Surfaces.RemoveAt idx
                cap.OnSurfaceClosed st.Id
            let onCommit (frame: CommittedSurfaceFrame) =
                recordCommitChain cap true
                cap.OnCommit frame
            let st : SurfaceState = {
                Id = sid
                Generation = surfRev.Generation
                Policy = cap.Policy
                RevNode = surfRev
                Closed = false
                CommitSerial = 0UL
                Meta = defaultSurfaceMeta
                CurrentFrame = None
                PendingEvents = ResizeArray<SurfaceEvent>()
                EventSubscribers = ResizeArray<SurfaceEvent -> unit>()
                OnCommit = onCommit
                OnClose = onClose
                MaxEventQueue = 256
            }
            match registerRevocationHook surfRev (fun () -> closeSurfaceState st) with
            | MemResult.Err _ -> Err Revoked
            | MemResult.Ok () ->
                incSurfaceChain cap
                cap.Surfaces.Add st
                Ok ({ State = st }, { State = st })

/// Close a SurfaceCap explicitly and idempotently (releases retained MemRegionCap
/// and fires its revocation subtree so any nested compositors tear down cleanly).
let closeSurface (surf: SurfaceCap) : unit =
    revokeNode surf.State.RevNode
    closeSurfaceState surf.State

/// Update surface metadata, strictly enforcing AllowOverlays and never letting
/// clients override CompositorPolicy.ForcedBadge.
let setSurfaceMeta (surf: SurfaceCap) (meta: SurfaceMeta) : CompositorResult<unit> =
    if not (isSurfaceLive surf) then Err SurfaceClosed
    elif meta.Overlay && not surf.State.Policy.AllowOverlays then Err OverlayDenied
    elif meta.MinW < 0 || meta.MinH < 0 || meta.MaxW < 0 || meta.MaxH < 0 then Err InvalidGeometry
    else
        surf.State.Meta <- meta
        Ok ()

/// Zero-copy surface commit: validates bounds, pixel quota, rights, and fence,
/// retains an attenuated read-only MemRegionCap reference (0 pixel copies!),
/// attaches the unforgeable EffectiveBadge from CompositorPolicy, and delivers
/// to the host compositor sink.
let commitSurface
    (surf: SurfaceCap)
    (buf: MemRegionCap)
    (fmt: PixelFormat)
    (w: int)
    (h: int)
    (stride: int)
    (damage: DamageRect)
    (acquireFence: AcquireFence)
    : CompositorResult<uint64> =
    let st = surf.State
    if not (isSurfaceLive surf) then Err SurfaceClosed
    elif not (MemRegionCap.isLive buf) then Err InvalidBuffer
    elif not buf.Rights.Read then Err BufferRightsDenied
    elif not (isFenceReady acquireFence) then Err FenceNotReady
    elif w <= 0 || h <= 0 || w > 16384 || h > 16384 then Err InvalidGeometry
    else
        let pixels = int64 w * int64 h
        let bpp = bytesPerPixel fmt
        let minStride = w * bpp
        if pixels > st.Policy.MaxPixels then Err PixelLimitExceeded
        elif stride < minStride then Err InvalidGeometry
        elif int64 stride * int64 h > buf.Length then Err InvalidBuffer
        else
            let clampedDamage : DamageRect = {
                X = max 0 (min w damage.X)
                Y = max 0 (min h damage.Y)
                W = max 0 (min (w - max 0 (min w damage.X)) damage.W)
                H = max 0 (min (h - max 0 (min h damage.Y)) damage.H)
            }
            // Zero-copy retention: derive a read-only child MemRegionCap sharing
            // the exact same Core & backing pages without copying a single pixel.
            match MemRegionCap.attenuateRights buf rightsReadOnly with
            | MemResult.Err MemError.Revoked -> Err InvalidBuffer
            | MemResult.Err _ -> Err BufferRightsDenied
            | MemResult.Ok retained ->
                let prev = st.CurrentFrame
                st.CommitSerial <- st.CommitSerial + 1UL
                let frame : CommittedSurfaceFrame = {
                    SurfaceId = st.Id
                    Generation = st.Generation
                    Serial = st.CommitSerial
                    Buffer = retained
                    Format = fmt
                    Width = w
                    Height = h
                    Stride = stride
                    Damage = clampedDamage
                    AcquireFence = acquireFence
                    EffectiveBadge = st.Policy.ForcedBadge
                    Meta = st.Meta
                }
                st.CurrentFrame <- Some frame
                match prev with
                | Some oldFrame -> MemRegionCap.release oldFrame.Buffer
                | None -> ()
                st.OnCommit frame
                Ok frame.Serial

// ============================================================================
// Typed SurfaceEvent Delivery (Host -> SurfaceCap)
// ============================================================================

let pushHostEvent (host: SurfaceHostHandle) (ev: SurfaceEvent) : CompositorResult<unit> =
    let st = host.State
    if st.Closed || not (isNodeLive st.RevNode) then Err SurfaceClosed
    else
        if st.PendingEvents.Count >= st.MaxEventQueue then
            st.PendingEvents.RemoveAt 0
        st.PendingEvents.Add ev
        let mutable i = 0
        while i < st.EventSubscribers.Count do
            st.EventSubscribers.[i] ev
            i <- i + 1
        Ok ()

let pollSurfaceEvent (surf: SurfaceCap) : SurfaceEvent option =
    let st = surf.State
    if st.PendingEvents.Count = 0 then None
    else
        let ev = st.PendingEvents.[0]
        st.PendingEvents.RemoveAt 0
        Some ev

let drainSurfaceEvents (surf: SurfaceCap) : SurfaceEvent list =
    let st = surf.State
    let mutable out = []
    let mutable i = st.PendingEvents.Count - 1
    while i >= 0 do
        out <- st.PendingEvents.[i] :: out
        i <- i - 1
    st.PendingEvents.Clear ()
    out

let subscribeSurfaceEvents (surf: SurfaceCap) (handler: SurfaceEvent -> unit) : CompositorResult<unit> =
    if not (isSurfaceLive surf) then Err SurfaceClosed
    else
        surf.State.EventSubscribers.Add handler
        Ok ()

// ============================================================================
// Graphics.protocol.fs Bridge Helpers (Wire Interop)
// ============================================================================

let openWindowOfMeta (w: int) (h: int) (meta: SurfaceMeta) : Graphics.OpenWindow =
    { W = w
      H = h
      Flags = if meta.Overlay then 1 else 0
      X = meta.X
      Y = meta.Y
      Placement = 0 }

let frameMetadataOfCommitted (sid: int) (frame: CommittedSurfaceFrame) (image: Wire.SharedBuffer) : Graphics.Frame =
    { Sid = sid
      Serial = int (frame.Serial &&& 0x7FFFFFFFUL)
      Stride = frame.Stride
      Dx = frame.Damage.X
      Dy = frame.Damage.Y
      Dw = frame.Damage.W
      Dh = frame.Damage.H
      Image = image }

let encodeTitle (title: string) : Graphics.Title =
    let maxLen = min 40 title.Length
    let packWord (startIdx: int) : int64 =
        let mutable acc = 0L
        let mutable i = 0
        while i < 8 do
            let idx = startIdx + i
            if idx < maxLen then
                acc <- acc ||| ((int64 (int title.[idx] &&& 0xFF)) <<< (i * 8))
            i <- i + 1
        acc
    { Length = maxLen
      A = packWord 0
      B = packWord 8
      C = packWord 16
      D = packWord 24
      E = packWord 32 }

// ============================================================================
// Recursive Compositor (Litmus #5): Ordinary App Consuming 1 SurfaceCap and
// Serving an Attenuated CompositorCap with ForcedBadge & Cascading Revocation
// ============================================================================

type NestedCompositor = {
    OuterSurface: SurfaceCap
    ChildCompositor: CompositorCap
    Badge: string
    ChildHandles: ResizeArray<int64 * SurfaceHostHandle>
    mutable FocusedChildId: int64
    mutable PassThroughCommits: int64
    mutable ForwardedEvents: int64
    mutable ClosedChildren: int
}

let isNestedCompositorLive (nc: NestedCompositor) : bool =
    isSurfaceLive nc.OuterSurface && isCompositorLive nc.ChildCompositor

/// Create a NestedCompositor using ONLY one outer SurfaceCap (zero privileged
/// scanout, zero hardware GPU handle, zero ambient lookup).
/// Links the child CompositorCap's revocation tree directly to `outerSurface.RevNode`
/// so revoking the outer surface or root compositor cascades through the entire
/// nested tree atomically with 0 leaked refs.
let createNestedCompositor
    (outerSurface: SurfaceCap)
    (childPolicy: CompositorPolicy)
    : CompositorResult<NestedCompositor> =
    if not (isSurfaceLive outerSurface) then Err SurfaceClosed
    elif not (policyIsMonotonic outerSurface.State.Policy childPolicy) then Err NonMonotonicAttenuation
    else
        match deriveRevocationChild outerSurface.State.RevNode with
        | MemResult.Err _ -> Err Revoked
        | MemResult.Ok nestedRev ->
            let badgeText =
                match childPolicy.ForcedBadge with
                | Some b -> b
                | None -> ""
            let childHandles = ResizeArray<int64 * SurfaceHostHandle>()
            let ncRef : NestedCompositor option array = [| None |]

            let onChildCommit (frame: CommittedSurfaceFrame) : unit =
                match ncRef.[0] with
                | None -> ()
                | Some nc ->
                    if isSurfaceLive nc.OuterSurface then
                        // Zero-copy pass-through: forward the exact same MemRegionCap
                        // directly into our outer SurfaceCap without copying pixels!
                        // Combine our ForcedBadge with the child's metadata title.
                        let badgedMeta = {
                            frame.Meta with
                                AppId = if badgeText.Length > 0 then badgeText else frame.Meta.AppId
                                Overlay = false
                        }
                        setSurfaceMeta nc.OuterSurface badgedMeta |> ignore
                        match commitSurface nc.OuterSurface frame.Buffer frame.Format frame.Width frame.Height frame.Stride frame.Damage frame.AcquireFence with
                        | Ok _ -> nc.PassThroughCommits <- nc.PassThroughCommits + 1L
                        | Err _ -> ()

            let onChildClosed (sid: int64) : unit =
                match ncRef.[0] with
                | None -> ()
                | Some nc ->
                    nc.ClosedChildren <- nc.ClosedChildren + 1
                    let mutable idx = -1
                    let mutable i = 0
                    while i < nc.ChildHandles.Count && idx < 0 do
                        if fst nc.ChildHandles.[i] = sid then idx <- i
                        i <- i + 1
                    if idx >= 0 then nc.ChildHandles.RemoveAt idx
                    if nc.FocusedChildId = sid then
                        nc.FocusedChildId <- if nc.ChildHandles.Count > 0 then fst nc.ChildHandles.[0] else 0L

            let childComp : CompositorCap = {
                Id = 1L
                Policy = childPolicy
                Parent = None
                RevNode = nestedRev
                Revoke = fun () -> revokeNode nestedRev
                ActiveSurfaces = 0
                TotalCommits = 0L
                ZeroCopyCommits = 0L
                Surfaces = ResizeArray<SurfaceState>()
                OnCommit = onChildCommit
                OnSurfaceClosed = onChildClosed
                NextIdRef = [| 2L |]
            }
            let nc : NestedCompositor = {
                OuterSurface = outerSurface
                ChildCompositor = childComp
                Badge = badgeText
                ChildHandles = childHandles
                FocusedChildId = 0L
                PassThroughCommits = 0L
                ForwardedEvents = 0L
                ClosedChildren = 0
            }
            ncRef.[0] <- Some nc
            Ok nc

/// Mint a child surface inside the NestedCompositor and register it for input routing.
let createNestedChildSurface (nc: NestedCompositor) : CompositorResult<SurfaceCap * SurfaceHostHandle> =
    if not (isNestedCompositorLive nc) then Err Revoked
    else
        match createSurface nc.ChildCompositor with
        | Err e -> Err e
        | Ok (surf, host) ->
            nc.ChildHandles.Add (surfaceId surf, host)
            if nc.FocusedChildId = 0L then nc.FocusedChildId <- surfaceId surf
            Ok (surf, host)

/// Set which child surface receives routed input events from the outer surface.
let focusNestedChild (nc: NestedCompositor) (childSurfaceId: int64) : bool =
    let mutable found = false
    let mutable i = 0
    while i < nc.ChildHandles.Count && not found do
        if fst nc.ChildHandles.[i] = childSurfaceId then found <- true
        i <- i + 1
    if found then nc.FocusedChildId <- childSurfaceId
    found

/// Pump all pending SurfaceEvents from the outer SurfaceCap and route them to
/// the currently focused child surface (or all children on CloseRequested).
let pumpNestedInput (nc: NestedCompositor) : int =
    if not (isNestedCompositorLive nc) then 0
    else
        let events = drainSurfaceEvents nc.OuterSurface
        let mutable routed = 0
        for ev in events do
            match ev with
            | CloseRequested ->
                let mutable i = 0
                while i < nc.ChildHandles.Count do
                    pushHostEvent (snd nc.ChildHandles.[i]) CloseRequested |> ignore
                    routed <- routed + 1
                    nc.ForwardedEvents <- nc.ForwardedEvents + 1L
                    i <- i + 1
            | _ ->
                let mutable target : SurfaceHostHandle option = None
                let mutable i = 0
                while i < nc.ChildHandles.Count && target.IsNone do
                    if fst nc.ChildHandles.[i] = nc.FocusedChildId then
                        target <- Some (snd nc.ChildHandles.[i])
                    i <- i + 1
                match target with
                | Some h ->
                    match pushHostEvent h ev with
                    | Ok () ->
                        routed <- routed + 1
                        nc.ForwardedEvents <- nc.ForwardedEvents + 1L
                    | Err _ -> ()
                | None -> ()
        routed
