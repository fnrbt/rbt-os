/// Screen/1 capability service: Powerbox-gated zero-copy compositor screen and
/// window capture with unspoofable recording indicator and instant fail-closed
/// revocation.
///
/// Security invariants:
///   1. Ambient capture is impossible: only a PowerboxAuthority minted by the
///      trusted Home/Prism desktop composition can issue a CaptureGrant.
///   2. Window-scoped isolation: a grant bound to WindowSurface(w) can ONLY
///      receive leases from window w's surface; sibling windows and outputs are
///      strictly isolated.
///   3. Zero pixel copies: publishOutputFrame / publishWindowFrame write only
///      64-byte read-only FrameLease descriptors (Paddr/Kva/Seq) to the SPSC ring.
///   4. Unspoofable recording badge: OsPanel / Prism read isCaptureActive () and
///      activeCaptureSummary () directly from compositor-owned state; no app can
///      clear or hide the indicator.
///   5. Instant fail-closed revocation: revokeCapture bumps generation, wipes
///      all ring slot descriptors, clears the badge when the last grant ends,
///      and causes all future acquires to fail with CaptureRevoked.
module ScreenCaptureSvc

open ScreenCaptureWire

[<Literal>]
let private MAX_OUTPUTS = 8
[<Literal>]
let private MAX_WINDOWS = 64
[<Literal>]
let private MAX_GRANTS = 32

/// Unforgeable authority held solely by trusted Home / Prism Powerbox.
type PowerboxAuthority =
    private { AuthoritySecret: int64; IssuerId: int }

type private SurfaceRecord =
    { mutable Active: bool
      mutable Id: int
      mutable OwnerPid: int
      mutable Width: int
      mutable Height: int
      mutable Stride: int
      mutable Format: int
      mutable Paddr: PAddr
      mutable Kva: KPtr
      mutable SurfaceGen: int64
      mutable ResizedPending: bool }

type private GrantSlot =
    { mutable Live: bool
      mutable Revoked: bool
      mutable SurfaceClosed: bool
      mutable GrantId: int64
      mutable Generation: int64
      mutable HolderPid: int
      mutable Target: ScreenTarget
      mutable RingKva: KPtr
      mutable RingPaddr: PAddr
      mutable SlotCount: int
      mutable PowerboxToken: int64
      mutable NextSeq: int64
      mutable FramesPublished: int64 }

type ServiceState =
    private
        { AuthoritySecret: int64
          Outputs: SurfaceRecord[]
          Windows: SurfaceRecord[]
          Grants: GrantSlot[]
          mutable NextGrantId: int64
          mutable GlobalGeneration: int64
          mutable ActiveGrantCount: int
          mutable ActiveOutputGrants: int
          mutable ActiveWindowGrants: int
          mutable TotalFramesPublished: int64
          mutable PixelCopyCount: int64 }

let private emptySurface () : SurfaceRecord =
    { Active = false; Id = 0; OwnerPid = 0; Width = 0; Height = 0; Stride = 0
      Format = FMT_UNKNOWN; Paddr = paddrOf 0L; Kva = kptrNull; SurfaceGen = 0L
      ResizedPending = false }

let private emptyGrant () : GrantSlot =
    { Live = false; Revoked = false; SurfaceClosed = false; GrantId = 0L
      Generation = 0L; HolderPid = 0; Target = EntireOutput 0
      RingKva = kptrNull; RingPaddr = paddrOf 0L; SlotCount = 0
      PowerboxToken = 0L; NextSeq = 0L; FramesPublished = 0L }

// Compositor-bound default indicator view for OsPanel / Prism top bar.
// Updated ONLY by trusted ServiceState transitions below; no external setter.
type private PanelIndicatorBinding =
    { mutable Bound: ServiceState option }

let private panelBinding : PanelIndicatorBinding = { Bound = None }

/// Create a fresh ScreenCaptureSvc instance paired with its unique unforgeable
/// PowerboxAuthority. Only trusted desktop composition calls this.
let createService (authoritySeed: int64) (bindPanel: bool) : struct (ServiceState * PowerboxAuthority) =
    let secret = if authoritySeed = 0L then 0x53435245454E31L else authoritySeed ^^^ 0x51A7C0DE4B179D33L
    let svc =
        { AuthoritySecret = secret
          Outputs = Array.init MAX_OUTPUTS (fun _ -> emptySurface ())
          Windows = Array.init MAX_WINDOWS (fun _ -> emptySurface ())
          Grants = Array.init MAX_GRANTS (fun _ -> emptyGrant ())
          NextGrantId = 1L
          GlobalGeneration = 1L
          ActiveGrantCount = 0
          ActiveOutputGrants = 0
          ActiveWindowGrants = 0
          TotalFramesPublished = 0L
          PixelCopyCount = 0L }
    let auth = { AuthoritySecret = secret; IssuerId = 1 }
    if bindPanel then panelBinding.Bound <- Some svc
    struct (svc, auth)

let private authorityValid (svc: ServiceState) (auth: PowerboxAuthority) : bool =
    auth.AuthoritySecret = svc.AuthoritySecret && auth.IssuerId > 0

let private computeToken (secret: int64) (grantId: int64) (gen: int64) (holderPid: int) (target: ScreenTarget) : int64 =
    let tk = int64 (targetKind target)
    let tid = int64 (targetId target)
    let mixed = secret ^^^ (grantId * 0x9E3779B97F4A7C15L) ^^^ (gen * 0xBF58476D1CE4E5B9L)
    mixed ^^^ (int64 holderPid <<< 17) ^^^ (tk <<< 40) ^^^ (tid * 0x94D049BB133111EBL)

// ---- Surface registration (compositor-internal) ----------------------------

let private findOutput (svc: ServiceState) (outputId: int) : int =
    let mutable found = -1
    let mutable i = 0
    while i < svc.Outputs.Length && found < 0 do
        if svc.Outputs.[i].Active && svc.Outputs.[i].Id = outputId then found <- i
        i <- i + 1
    found

let private findWindow (svc: ServiceState) (windowId: int) : int =
    let mutable found = -1
    let mutable i = 0
    while i < svc.Windows.Length && found < 0 do
        if svc.Windows.[i].Active && svc.Windows.[i].Id = windowId then found <- i
        i <- i + 1
    found

let registerOutput
    (svc: ServiceState)
    (outputId: int)
    (width: int)
    (height: int)
    (stride: int)
    (format: int)
    (paddr: PAddr)
    (kva: KPtr)
    : bool =
    if outputId < 0 || width <= 0 || height <= 0 || stride < width * screenFormatBpp format ||
       not (screenFormatValid format) || kIsNull kva || int64 paddr = 0L then false
    else
        let existing = findOutput svc outputId
        let idx =
            if existing >= 0 then existing
            else
                let mutable freeIdx = -1
                let mutable i = 0
                while i < svc.Outputs.Length && freeIdx < 0 do
                    if not svc.Outputs.[i].Active then freeIdx <- i
                    i <- i + 1
                freeIdx
        if idx < 0 then false
        else
            let s = svc.Outputs.[idx]
            let resized = s.Active && (s.Width <> width || s.Height <> height || s.Stride <> stride)
            s.Active <- true
            s.Id <- outputId
            s.OwnerPid <- 0
            s.Width <- width
            s.Height <- height
            s.Stride <- stride
            s.Format <- format
            s.Paddr <- paddr
            s.Kva <- kva
            s.SurfaceGen <- s.SurfaceGen + 1L
            s.ResizedPending <- resized
            if resized then
                for i = 0 to svc.Grants.Length - 1 do
                    let g = svc.Grants.[i]
                    if g.Live && not g.Revoked && targetEquals g.Target (EntireOutput outputId) then
                        ringSetSurfaceState g.RingKva SURFACE_STATE_RESIZED
            true

let registerWindow
    (svc: ServiceState)
    (windowId: int)
    (ownerPid: int)
    (width: int)
    (height: int)
    (stride: int)
    (format: int)
    (paddr: PAddr)
    (kva: KPtr)
    : bool =
    if windowId <= 0 || width <= 0 || height <= 0 || stride < width * screenFormatBpp format ||
       not (screenFormatValid format) || kIsNull kva || int64 paddr = 0L then false
    else
        let existing = findWindow svc windowId
        let idx =
            if existing >= 0 then existing
            else
                let mutable freeIdx = -1
                let mutable i = 0
                while i < svc.Windows.Length && freeIdx < 0 do
                    if not svc.Windows.[i].Active then freeIdx <- i
                    i <- i + 1
                freeIdx
        if idx < 0 then false
        else
            let s = svc.Windows.[idx]
            let resized = s.Active && (s.Width <> width || s.Height <> height || s.Stride <> stride)
            s.Active <- true
            s.Id <- windowId
            s.OwnerPid <- ownerPid
            s.Width <- width
            s.Height <- height
            s.Stride <- stride
            s.Format <- format
            s.Paddr <- paddr
            s.Kva <- kva
            s.SurfaceGen <- s.SurfaceGen + 1L
            s.ResizedPending <- resized
            if resized then
                for i = 0 to svc.Grants.Length - 1 do
                    let g = svc.Grants.[i]
                    if g.Live && not g.Revoked && targetEquals g.Target (WindowSurface windowId) then
                        ringSetSurfaceState g.RingKva SURFACE_STATE_RESIZED
            true

let private recomputeCounts (svc: ServiceState) : unit =
    let mutable total = 0
    let mutable outputs = 0
    let mutable windows = 0
    for i = 0 to svc.Grants.Length - 1 do
        let g = svc.Grants.[i]
        if g.Live && not g.Revoked && not g.SurfaceClosed then
            total <- total + 1
            match g.Target with
            | EntireOutput _ -> outputs <- outputs + 1
            | WindowSurface _ -> windows <- windows + 1
    svc.ActiveGrantCount <- total
    svc.ActiveOutputGrants <- outputs
    svc.ActiveWindowGrants <- windows

/// Gracefully handle window close: marks every grant targeting this window as
/// SurfaceClosed, signals the SPSC ring, and updates the recording indicator.
let closeWindow (svc: ServiceState) (windowId: int) : int =
    let idx = findWindow svc windowId
    if idx >= 0 then
        svc.Windows.[idx].Active <- false
        svc.Windows.[idx].Paddr <- paddrOf 0L
        svc.Windows.[idx].Kva <- kptrNull
    let mutable affected = 0
    for i = 0 to svc.Grants.Length - 1 do
        let g = svc.Grants.[i]
        if g.Live && not g.Revoked && targetEquals g.Target (WindowSurface windowId) then
            g.SurfaceClosed <- true
            ringSetSurfaceState g.RingKva SURFACE_STATE_CLOSED
            affected <- affected + 1
    recomputeCounts svc
    affected

// ---- Powerbox-gated grant issuance -----------------------------------------

/// Ambient capture request without PowerboxAuthority ALWAYS fails closed.
let requestAmbientCapture (_svc: ServiceState) (_holderPid: int) (_target: ScreenTarget) : CaptureResult<CaptureGrant> =
    CaptureErr CaptureDeniedAmbient

let mintGrant
    (svc: ServiceState)
    (auth: PowerboxAuthority)
    (holderPid: int)
    (target: ScreenTarget)
    (ringKva: KPtr)
    (ringPaddr: PAddr)
    (slotCount: int)
    : CaptureResult<CaptureGrant> =
    if not (authorityValid svc auth) then
        CaptureErr CaptureDeniedAmbient
    elif holderPid <= 0 || kIsNull ringKva || int64 ringPaddr = 0L then
        CaptureErr CaptureBadGrant
    else
        let surfaceIdx =
            match target with
            | EntireOutput id -> findOutput svc id
            | WindowSurface id -> findWindow svc id
        if surfaceIdx < 0 then
            CaptureErr CaptureInvalidTarget
        else
            let surface =
                match target with
                | EntireOutput _ -> svc.Outputs.[surfaceIdx]
                | WindowSurface _ -> svc.Windows.[surfaceIdx]
            let mutable freeSlot = -1
            let mutable i = 0
            while i < svc.Grants.Length && freeSlot < 0 do
                if not svc.Grants.[i].Live then freeSlot <- i
                i <- i + 1
            if freeSlot < 0 then
                CaptureErr CaptureRingFull
            else
                let gid = svc.NextGrantId
                let gen = svc.GlobalGeneration
                if not (ringInit ringKva slotCount gen) then
                    CaptureErr CaptureBadGrant
                else
                    svc.NextGrantId <- gid + 1L
                    let tok = computeToken svc.AuthoritySecret gid gen holderPid target
                    let g = svc.Grants.[freeSlot]
                    g.Live <- true
                    g.Revoked <- false
                    g.SurfaceClosed <- false
                    g.GrantId <- gid
                    g.Generation <- gen
                    g.HolderPid <- holderPid
                    g.Target <- target
                    g.RingKva <- ringKva
                    g.RingPaddr <- ringPaddr
                    g.SlotCount <- slotCount
                    g.PowerboxToken <- tok
                    g.NextSeq <- 1L
                    g.FramesPublished <- 0L
                    recomputeCounts svc
                    CaptureOk
                        { GrantId = gid
                          Generation = gen
                          HolderPid = holderPid
                          Target = target
                          RingKva = ringKva
                          RingPaddr = ringPaddr
                          SlotCount = slotCount
                          MaxWidth = surface.Width
                          MaxHeight = surface.Height
                          PowerboxToken = tok }

// ---- Instant fail-closed revocation ----------------------------------------

let revokeCapture (svc: ServiceState) (auth: PowerboxAuthority) (grantId: int64) : bool =
    if not (authorityValid svc auth) || grantId <= 0L then false
    else
        let mutable revoked = false
        for i = 0 to svc.Grants.Length - 1 do
            let g = svc.Grants.[i]
            if g.Live && g.GrantId = grantId && not g.Revoked then
                svc.GlobalGeneration <- svc.GlobalGeneration + 1L
                g.Revoked <- true
                g.Live <- false
                g.PowerboxToken <- 0L
                ringMarkRevoked g.RingKva svc.GlobalGeneration
                revoked <- true
        if revoked then recomputeCounts svc
        revoked

let revokeAll (svc: ServiceState) (auth: PowerboxAuthority) : int =
    if not (authorityValid svc auth) then 0
    else
        let mutable count = 0
        for i = 0 to svc.Grants.Length - 1 do
            let g = svc.Grants.[i]
            if g.Live && not g.Revoked then
                svc.GlobalGeneration <- svc.GlobalGeneration + 1L
                g.Revoked <- true
                g.Live <- false
                g.PowerboxToken <- 0L
                ringMarkRevoked g.RingKva svc.GlobalGeneration
                count <- count + 1
        recomputeCounts svc
        count

// ---- Zero-copy RO shared-surface frame handoff -----------------------------

let private publishToTarget
    (svc: ServiceState)
    (target: ScreenTarget)
    (paddr: PAddr)
    (kva: KPtr)
    (width: int)
    (height: int)
    (stride: int)
    (format: int)
    (timestampNs: int64)
    (resized: bool)
    : int =
    let tKind = targetKind target
    let tId = targetId target
    let flags = LEASE_FLAG_RO ||| (if resized then LEASE_FLAG_RESIZED else 0)
    let mutable delivered = 0
    for i = 0 to svc.Grants.Length - 1 do
        let g = svc.Grants.[i]
        if g.Live && not g.Revoked && not g.SurfaceClosed && targetEquals g.Target target then
            let seq = g.NextSeq
            let lease =
                { SlotIdx = 0
                  Width = width
                  Height = height
                  Stride = stride
                  Format = format
                  Seq = seq
                  TimestampNs = timestampNs
                  Paddr = paddr
                  Kva = kva }
            match ringPublish g.RingKva g.Generation lease flags tKind tId with
            | None ->
                g.NextSeq <- seq + 1L
                g.FramesPublished <- g.FramesPublished + 1L
                svc.TotalFramesPublished <- svc.TotalFramesPublished + 1L
                delivered <- delivered + 1
            | Some _ -> ()
    delivered

/// Publish an entire output's scanout surface zero-copy to matching grants.
let publishOutputFrame
    (svc: ServiceState)
    (outputId: int)
    (paddr: PAddr)
    (kva: KPtr)
    (width: int)
    (height: int)
    (stride: int)
    (format: int)
    (timestampNs: int64)
    : int =
    let idx = findOutput svc outputId
    if idx < 0 || kIsNull kva || int64 paddr = 0L then 0
    else
        let s = svc.Outputs.[idx]
        let resized = s.ResizedPending || s.Width <> width || s.Height <> height || s.Stride <> stride
        s.Width <- width
        s.Height <- height
        s.Stride <- stride
        s.Format <- format
        s.Paddr <- paddr
        s.Kva <- kva
        s.ResizedPending <- false
        publishToTarget svc (EntireOutput outputId) paddr kva width height stride format timestampNs resized

/// Publish a single window surface zero-copy ONLY to grants bound to that window.
let publishWindowFrame
    (svc: ServiceState)
    (windowId: int)
    (paddr: PAddr)
    (kva: KPtr)
    (width: int)
    (height: int)
    (stride: int)
    (format: int)
    (timestampNs: int64)
    : int =
    let idx = findWindow svc windowId
    if idx < 0 || kIsNull kva || int64 paddr = 0L then 0
    else
        let s = svc.Windows.[idx]
        let resized = s.ResizedPending || s.Width <> width || s.Height <> height || s.Stride <> stride
        s.Width <- width
        s.Height <- height
        s.Stride <- stride
        s.Format <- format
        s.Paddr <- paddr
        s.Kva <- kva
        s.ResizedPending <- false
        publishToTarget svc (WindowSurface windowId) paddr kva width height stride format timestampNs resized

/// Consumer acquires the next RO shared-surface FrameLease from its grant's ring.
/// Fails closed immediately if the grant was forged, mismatched, or revoked.
let acquireFrame (svc: ServiceState) (grant: CaptureGrant) : CaptureResult<FrameLease> =
    let expectedTok = computeToken svc.AuthoritySecret grant.GrantId grant.Generation grant.HolderPid grant.Target
    if grant.GrantId <= 0L || grant.PowerboxToken = 0L || grant.PowerboxToken <> expectedTok then
        CaptureErr CaptureBadGrant
    else
        let mutable found = -1
        let mutable i = 0
        while i < svc.Grants.Length && found < 0 do
            if svc.Grants.[i].GrantId = grant.GrantId then found <- i
            i <- i + 1
        if found < 0 then
            CaptureErr CaptureRevoked
        else
            let g = svc.Grants.[found]
            if not g.Live || g.Revoked || g.Generation <> grant.Generation ||
               g.PowerboxToken <> grant.PowerboxToken || g.HolderPid <> grant.HolderPid ||
               not (targetEquals g.Target grant.Target) then
                CaptureErr CaptureRevoked
            else
                ringTryAcquire g.RingKva g.Generation (targetKind g.Target) (targetId g.Target)

let pixelCopyCount (svc: ServiceState) : int64 = svc.PixelCopyCount
let totalFramesPublished (svc: ServiceState) : int64 = svc.TotalFramesPublished

// ---- Unspoofable compositor recording indicator state ----------------------

let isCaptureActiveIn (svc: ServiceState) : bool = svc.ActiveGrantCount > 0

let activeCaptureSummaryIn (svc: ServiceState) : CaptureIndicatorSummary =
    let mutable firstKind = TARGET_NONE
    let mutable firstId = 0
    let mutable i = 0
    while i < svc.Grants.Length && firstKind = TARGET_NONE do
        let g = svc.Grants.[i]
        if g.Live && not g.Revoked && not g.SurfaceClosed then
            firstKind <- targetKind g.Target
            firstId <- targetId g.Target
        i <- i + 1
    let label =
        if svc.ActiveGrantCount <= 0 then ""
        elif svc.ActiveOutputGrants > 0 && svc.ActiveWindowGrants > 0 then "REC Screen+Win"
        elif svc.ActiveOutputGrants > 0 then "REC Screen"
        else "REC Window"
    { ActiveCount = svc.ActiveGrantCount
      OutputCount = svc.ActiveOutputGrants
      WindowCount = svc.ActiveWindowGrants
      FirstTargetKind = firstKind
      FirstTargetId = firstId
      TotalFramesPublished = svc.TotalFramesPublished
      Label = label }

/// Direct read-only compositor indicator for OsPanel / Prism top bar.
let isCaptureActive () : bool =
    match panelBinding.Bound with
    | Some svc -> isCaptureActiveIn svc
    | None -> false

/// Direct read-only capture summary for OsPanel / Prism top bar.
let activeCaptureSummary () : CaptureIndicatorSummary =
    match panelBinding.Bound with
    | Some svc -> activeCaptureSummaryIn svc
    | None ->
        { ActiveCount = 0
          OutputCount = 0
          WindowCount = 0
          FirstTargetKind = TARGET_NONE
          FirstTargetId = 0
          TotalFramesPublished = 0L
          Label = "" }
