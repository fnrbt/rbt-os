module VirtualDisplay

// ============================================================================
// First-Class Virtual Remote Outputs, Barrier Seamless Edge Warp,
// Zero-Trust Gesture-Drag Authorization & DP<->HDMI Input-Switch Handoff
// (services/compositor/VirtualDisplay.fs).
//
// Architectural invariants (os/ARCHITECTURE.md):
//   - 100% pure F#, ZERO ambient authority, ZERO global mutable state, ZERO [<NoAlloc>].
//   - Universal non-specialness: DisplayManager holds only explicitly wired
//     output/window state and mints an unforgeable TrustedSeatToken for local
//     compositor drag gestures.
//   - Every window starts with AuthorizedPeers = peerSetEmpty (zero ambient exposure).
//   - Remote peers can NEVER request window authorization, spoof global hotkeys
//     or Powerbox dialogs, inject input to unauthorized windows, or read the
//     clipboard without an explicit host-side paste grant.
//   - Compiles cleanly under both rbtc --kernel and dotnet fsi --define:HOST_TEST.
// ============================================================================

open CompositorCap
open RemoteDisplayWire

// ============================================================================
// Unforgeable Trusted Seat Authority (Compositor-Only Drag & Escape Gestures)
// ============================================================================

type TrustedSeatToken =
    private { SeatSecret: int64 }

// ============================================================================
// Unified Output & Window State
// ============================================================================

type DisplayOutput = {
    Id: OutputId
    Kind: OutputKind
    mutable Geometry: OutputGeometry
    mutable Connected: bool
    mutable Active: bool
    Neighbors: ResizeArray<OutputEdge * OutputId>
}

type ManagedWindow = {
    Id: WindowId
    Generation: int64
    Title: string
    AppId: string
    SurfaceHost: SurfaceHostHandle option
    IsPowerboxOrSystem: bool
    mutable Geometry: Rect
    mutable SavedPhysicalSlot: (string * Rect) option
    mutable CurrentOutput: OutputId
    mutable AuthorizedPeers: PeerSet
    mutable RemoteMappedPeer: PeerId option
    mutable Visible: bool
    mutable LastInputEvents: int64
}

type PointerFocusMode =
    | LocalPhysical of outputId: OutputId
    | RemoteVirtual of peerId: PeerId * outputId: OutputId

type CompositorBridgeAction =
    | ActionMapRemoteWindow of peerId: PeerId * windowId: WindowId * generation: int64 * title: string * appId: string * geom: Rect
    | ActionUnmapRemoteWindow of peerId: PeerId * windowId: WindowId * generation: int64 * reasonCode: uint16
    | ActionUpdateRemoteGeometry of peerId: PeerId * windowId: WindowId * geom: Rect
    | ActionBarrierEnter of peerId: PeerId * localX: int * localY: int * mods: uint32 * serial: uint32
    | ActionBarrierLeave of peerId: PeerId * serial: uint32
    | ActionBarrierPointer of peerId: PeerId * localX: int * localY: int * buttons: uint32 * timeMs: uint32
    | ActionBarrierKey of peerId: PeerId * keycode: uint32 * pressed: bool * mods: uint32 * timeMs: uint32
    | ActionPeerRevoked of peerId: PeerId

type DisplaySecurityTelemetry = {
    mutable BarrierWarpsToRemote: int64
    mutable BarrierReturnsToLocal: int64
    mutable EscapeChordReturns: int64
    mutable TrustedDragAuthorizations: int64
    mutable RejectedRemoteAuthAttempts: int64
    mutable RejectedPowerboxDragAttempts: int64
    mutable RejectedUnauthorizedWindowInput: int64
    mutable RejectedStaleGenerationInput: int64
    mutable RejectedGlobalHotkeys: int64
    mutable RejectedPowerboxSpoofs: int64
    mutable RejectedAmbientClipboard: int64
    mutable RejectedForeignEdgeReturn: int64
    mutable HandoffAuthorizedStayed: int64
    mutable HandoffUnauthorizedEvacuated: int64
    mutable HandoffReturnedToLocalOutput: int64
    mutable PeerRevocations: int64
    mutable WindowRevocations: int64
    mutable AcceptedRemoteWindowInputs: int64
}

type DisplayManager = {
    SeatSecret: int64
    Outputs: ResizeArray<DisplayOutput>
    Windows: ResizeArray<ManagedWindow>
    PendingActions: ResizeArray<CompositorBridgeAction>
    Telemetry: DisplaySecurityTelemetry
    mutable NextWindowId: int64
    mutable NextGeneration: int64
    mutable PointerX: int
    mutable PointerY: int
    mutable FocusMode: PointerFocusMode
    mutable FocusedWindow: WindowId option
    mutable BarrierSerial: uint32
    mutable CurrentMods: uint32
}

let [<Literal>] UNMAP_REASON_REVOKED = 1us
let [<Literal>] UNMAP_REASON_HANDOFF_LOCAL = 2us
let [<Literal>] UNMAP_REASON_CLOSED = 3us
let [<Literal>] UNMAP_REASON_DRAGGED_BACK = 4us

let createDisplayManager (authoritySeed: int64) : struct (DisplayManager * TrustedSeatToken) =
    let secret = if authoritySeed = 0L then 0x56444953504C4159L else authoritySeed ^^^ 0x6A09E667F3BCC908L
    let mgr : DisplayManager = {
        SeatSecret = secret
        Outputs = ResizeArray<DisplayOutput>()
        Windows = ResizeArray<ManagedWindow>()
        PendingActions = ResizeArray<CompositorBridgeAction>()
        Telemetry = {
            BarrierWarpsToRemote = 0L
            BarrierReturnsToLocal = 0L
            EscapeChordReturns = 0L
            TrustedDragAuthorizations = 0L
            RejectedRemoteAuthAttempts = 0L
            RejectedPowerboxDragAttempts = 0L
            RejectedUnauthorizedWindowInput = 0L
            RejectedStaleGenerationInput = 0L
            RejectedGlobalHotkeys = 0L
            RejectedPowerboxSpoofs = 0L
            RejectedAmbientClipboard = 0L
            RejectedForeignEdgeReturn = 0L
            HandoffAuthorizedStayed = 0L
            HandoffUnauthorizedEvacuated = 0L
            HandoffReturnedToLocalOutput = 0L
            PeerRevocations = 0L
            WindowRevocations = 0L
            AcceptedRemoteWindowInputs = 0L
        }
        NextWindowId = 1L
        NextGeneration = 1L
        PointerX = 100
        PointerY = 100
        FocusMode = LocalPhysical (OutputId "none")
        FocusedWindow = None
        BarrierSerial = 0u
        CurrentMods = 0u
    }
    struct (mgr, { SeatSecret = secret })

let private seatValid (mgr: DisplayManager) (tok: TrustedSeatToken) : bool =
    tok.SeatSecret = mgr.SeatSecret

let isTrustedSeatValid (mgr: DisplayManager) (tok: TrustedSeatToken) : bool =
    seatValid mgr tok

let drainBridgeActions (mgr: DisplayManager) : CompositorBridgeAction list =
    let mutable out = []
    let mutable i = mgr.PendingActions.Count - 1
    while i >= 0 do
        out <- mgr.PendingActions.[i] :: out
        i <- i - 1
    mgr.PendingActions.Clear ()
    out

// ============================================================================
// Output Lookup & Topology Helpers
// ============================================================================

let findOutput (mgr: DisplayManager) (id: OutputId) : DisplayOutput option =
    let mutable found = None
    let mutable i = 0
    while i < mgr.Outputs.Count && found.IsNone do
        if outputIdEquals mgr.Outputs.[i].Id id then found <- Some mgr.Outputs.[i]
        i <- i + 1
    found

let findPhysicalOutputByConnector (mgr: DisplayManager) (connectorId: string) : DisplayOutput option =
    let mutable found = None
    let mutable i = 0
    while i < mgr.Outputs.Count && found.IsNone do
        match mgr.Outputs.[i].Kind with
        | PhysicalOutput c when c = connectorId -> found <- Some mgr.Outputs.[i]
        | _ -> ()
        i <- i + 1
    found

let findVirtualOutputByPeer (mgr: DisplayManager) (peerId: PeerId) : DisplayOutput option =
    let mutable found = None
    let mutable i = 0
    while i < mgr.Outputs.Count && found.IsNone do
        match mgr.Outputs.[i].Kind with
        | VirtualRemoteOutput (p, _) when peerIdEquals p peerId -> found <- Some mgr.Outputs.[i]
        | _ -> ()
        i <- i + 1
    found

let findVirtualOutputBySlotHint (mgr: DisplayManager) (slotConnector: string) : DisplayOutput option =
    let mutable found = None
    let mutable i = 0
    while i < mgr.Outputs.Count && found.IsNone do
        match mgr.Outputs.[i].Kind with
        | VirtualRemoteOutput (_, Some hint) when hint = slotConnector -> found <- Some mgr.Outputs.[i]
        | _ -> ()
        i <- i + 1
    found

let findPrimaryLivePhysicalOutput (mgr: DisplayManager) : DisplayOutput option =
    let mutable found = None
    let mutable i = 0
    while i < mgr.Outputs.Count && found.IsNone do
        let o = mgr.Outputs.[i]
        match o.Kind with
        | PhysicalOutput _ when o.Connected && o.Active -> found <- Some o
        | _ -> ()
        i <- i + 1
    found

let findWindow (mgr: DisplayManager) (wid: WindowId) : ManagedWindow option =
    let mutable found = None
    let mutable i = 0
    while i < mgr.Windows.Count && found.IsNone do
        if windowIdEquals mgr.Windows.[i].Id wid then found <- Some mgr.Windows.[i]
        i <- i + 1
    found

let private pointInOutput (o: DisplayOutput) (x: int) (y: int) : bool =
    o.Connected
    && o.Active
    && x >= o.Geometry.X
    && x < o.Geometry.X + o.Geometry.W
    && y >= o.Geometry.Y
    && y < o.Geometry.Y + o.Geometry.H

let private findActiveOutputAtPoint (mgr: DisplayManager) (x: int) (y: int) : DisplayOutput option =
    let mutable found = None
    let mutable i = 0
    while i < mgr.Outputs.Count && found.IsNone do
        if pointInOutput mgr.Outputs.[i] x y then found <- Some mgr.Outputs.[i]
        i <- i + 1
    found

let private clampInt (lo: int) (hi: int) (v: int) : int =
    if v < lo then lo elif v > hi then hi else v

let private clampRectToOutput (r: Rect) (o: DisplayOutput) : Rect =
    let w = clampInt 64 o.Geometry.W r.W
    let h = clampInt 64 o.Geometry.H r.H
    let maxX = o.Geometry.X + o.Geometry.W - w
    let maxY = o.Geometry.Y + o.Geometry.H - h
    { X = clampInt o.Geometry.X maxX r.X
      Y = clampInt o.Geometry.Y maxY r.Y
      W = w
      H = h }

let addPhysicalOutput (mgr: DisplayManager) (connectorId: string) (geom: OutputGeometry) : DisplayOutput =
    let oid = OutputId ("phys:" + connectorId)
    let out : DisplayOutput = {
        Id = oid
        Kind = PhysicalOutput connectorId
        Geometry = geom
        Connected = true
        Active = true
        Neighbors = ResizeArray<OutputEdge * OutputId>()
    }
    mgr.Outputs.Add out
    match mgr.FocusMode with
    | LocalPhysical (OutputId "none") ->
        mgr.FocusMode <- LocalPhysical oid
        mgr.PointerX <- geom.X + geom.W / 2
        mgr.PointerY <- geom.Y + geom.H / 2
    | _ -> ()
    out

let addVirtualRemoteOutput
    (mgr: DisplayManager)
    (peerId: PeerId)
    (physicalSlotHint: string option)
    (geom: OutputGeometry)
    (initiallyActive: bool)
    : DisplayOutput =
    let oid = OutputId ("virt:" + peerIdValue peerId)
    let out : DisplayOutput = {
        Id = oid
        Kind = VirtualRemoteOutput (peerId, physicalSlotHint)
        Geometry = geom
        Connected = initiallyActive
        Active = initiallyActive
        Neighbors = ResizeArray<OutputEdge * OutputId>()
    }
    mgr.Outputs.Add out
    out

let linkOutputEdge (mgr: DisplayManager) (a: OutputId) (edgeOnA: OutputEdge) (b: OutputId) : bool =
    match findOutput mgr a, findOutput mgr b with
    | Some oa, Some ob ->
        oa.Neighbors.Add (edgeOnA, b)
        ob.Neighbors.Add (oppositeEdge edgeOnA, a)
        true
    | _ -> false

// ============================================================================
// Window Creation & Zero-Trust Per-Peer Authorization
// ============================================================================

/// Create a managed window. AuthorizedPeers ALWAYS starts EMPTY (zero ambient
/// exposure to any remote peer).
let createWindow
    (mgr: DisplayManager)
    (title: string)
    (appId: string)
    (outputId: OutputId)
    (geom: Rect)
    (surfaceHost: SurfaceHostHandle option)
    (isPowerboxOrSystem: bool)
    : ManagedWindow =
    let wid = WindowId mgr.NextWindowId
    let gen = mgr.NextGeneration
    mgr.NextWindowId <- mgr.NextWindowId + 1L
    mgr.NextGeneration <- mgr.NextGeneration + 1L
    let win : ManagedWindow = {
        Id = wid
        Generation = gen
        Title = title
        AppId = appId
        SurfaceHost = surfaceHost
        IsPowerboxOrSystem = isPowerboxOrSystem
        Geometry = geom
        SavedPhysicalSlot = None
        CurrentOutput = outputId
        AuthorizedPeers = peerSetEmpty // ZERO ambient exposure!
        RemoteMappedPeer = None
        Visible = true
        LastInputEvents = 0L
    }
    mgr.Windows.Add win
    win

let isWindowAuthorizedForPeer (mgr: DisplayManager) (wid: WindowId) (peerId: PeerId) : bool =
    match findWindow mgr wid with
    | None -> false
    | Some w -> not w.IsPowerboxOrSystem && peerSetContains peerId w.AuthorizedPeers

let isWindowMappedOnPeer (mgr: DisplayManager) (wid: WindowId) (peerId: PeerId) : bool =
    match findWindow mgr wid with
    | None -> false
    | Some w ->
        not w.IsPowerboxOrSystem
        && peerSetContains peerId w.AuthorizedPeers
        && match w.RemoteMappedPeer with
           | Some p -> peerIdEquals p peerId
           | None -> false

/// Explicit fail-closed rejection if any remote peer attempts to request or
/// self-authorize a window over the wire (NEVER permitted!).
let rejectRemoteAuthorizationRequest (mgr: DisplayManager) (_fromPeer: PeerId) (_wid: WindowId) : Result<unit, string> =
    mgr.Telemetry.RejectedRemoteAuthAttempts <- mgr.Telemetry.RejectedRemoteAuthAttempts + 1L
    Result.Error "remote_window_authorization_forbidden"

/// Trusted compositor drag gesture: moves `wid` to `(newX, newY)`.
/// ONLY when this trusted compositor gesture drags a non-system window onto an
/// active `VirtualRemoteOutput(peerId, _)` does `peerId` enter `win.AuthorizedPeers`!
let dragWindowWithSeat
    (mgr: DisplayManager)
    (seat: TrustedSeatToken)
    (wid: WindowId)
    (newX: int)
    (newY: int)
    : Result<OutputId, string> =
    if not (seatValid mgr seat) then
        mgr.Telemetry.RejectedRemoteAuthAttempts <- mgr.Telemetry.RejectedRemoteAuthAttempts + 1L
        Result.Error "invalid_seat_token"
    else
        match findWindow mgr wid with
        | None -> Result.Error "window_not_found"
        | Some win ->
            let centerX = newX + win.Geometry.W / 2
            let centerY = newY + win.Geometry.H / 2
            match findActiveOutputAtPoint mgr centerX centerY with
            | None -> Result.Error "drag_target_outside_outputs"
            | Some targetOut ->
                match targetOut.Kind with
                | VirtualRemoteOutput (peerId, _) ->
                    if win.IsPowerboxOrSystem then
                        mgr.Telemetry.RejectedPowerboxDragAttempts <- mgr.Telemetry.RejectedPowerboxDragAttempts + 1L
                        Result.Error "powerbox_system_window_cannot_leave_physical"
                    else
                        let wasAuthorized = peerSetContains peerId win.AuthorizedPeers
                        if not wasAuthorized then
                            win.AuthorizedPeers <- peerSetAdd peerId win.AuthorizedPeers
                            mgr.Telemetry.TrustedDragAuthorizations <- mgr.Telemetry.TrustedDragAuthorizations + 1L
                        let newGeom = { win.Geometry with X = newX; Y = newY }
                        win.Geometry <- newGeom
                        win.CurrentOutput <- targetOut.Id
                        match win.RemoteMappedPeer with
                        | Some oldPeer when not (peerIdEquals oldPeer peerId) ->
                            mgr.PendingActions.Add (ActionUnmapRemoteWindow (oldPeer, win.Id, win.Generation, UNMAP_REASON_DRAGGED_BACK))
                            win.RemoteMappedPeer <- Some peerId
                            mgr.PendingActions.Add (ActionMapRemoteWindow (peerId, win.Id, win.Generation, win.Title, win.AppId, newGeom))
                        | Some _ ->
                            mgr.PendingActions.Add (ActionUpdateRemoteGeometry (peerId, win.Id, newGeom))
                        | None ->
                            win.RemoteMappedPeer <- Some peerId
                            mgr.PendingActions.Add (ActionMapRemoteWindow (peerId, win.Id, win.Generation, win.Title, win.AppId, newGeom))
                        Result.Ok targetOut.Id
                | PhysicalOutput _ ->
                    let newGeom = { win.Geometry with X = newX; Y = newY }
                    win.Geometry <- newGeom
                    win.CurrentOutput <- targetOut.Id
                    match win.RemoteMappedPeer with
                    | Some oldPeer ->
                        win.RemoteMappedPeer <- None
                        mgr.PendingActions.Add (ActionUnmapRemoteWindow (oldPeer, win.Id, win.Generation, UNMAP_REASON_DRAGGED_BACK))
                    | None -> ()
                    Result.Ok targetOut.Id

/// Revoke a single window's authorization for `peerId` and snap it back to a
/// live physical output if currently mapped on `peerId`.
let revokeWindowFromPeer (mgr: DisplayManager) (wid: WindowId) (peerId: PeerId) : bool =
    match findWindow mgr wid with
    | None -> false
    | Some win ->
        let hadAuth = peerSetContains peerId win.AuthorizedPeers
        win.AuthorizedPeers <- peerSetRemove peerId win.AuthorizedPeers
        if hadAuth then
            mgr.Telemetry.WindowRevocations <- mgr.Telemetry.WindowRevocations + 1L
        match win.RemoteMappedPeer with
        | Some mappedPeer when peerIdEquals mappedPeer peerId ->
            win.RemoteMappedPeer <- None
            mgr.PendingActions.Add (ActionUnmapRemoteWindow (peerId, win.Id, win.Generation, UNMAP_REASON_REVOKED))
            match findPrimaryLivePhysicalOutput mgr with
            | Some phys ->
                win.CurrentOutput <- phys.Id
                win.Geometry <- clampRectToOutput win.Geometry phys
            | None -> ()
            true
        | _ -> hadAuth

/// Immediately revoke `peerId`: strips `peerId` from EVERY window's
/// `AuthorizedPeers`, unmaps every remote surface, snaps windows safely back
/// to a physical output, returns Barrier focus to physical Monitor A, and
/// deactivates the peer's virtual output.
let revokePeer (mgr: DisplayManager) (peerId: PeerId) : int =
    let mutable unmappedCount = 0
    mgr.Telemetry.PeerRevocations <- mgr.Telemetry.PeerRevocations + 1L
    let primaryPhys = findPrimaryLivePhysicalOutput mgr
    let mutable i = 0
    while i < mgr.Windows.Count do
        let win = mgr.Windows.[i]
        if peerSetContains peerId win.AuthorizedPeers then
            win.AuthorizedPeers <- peerSetRemove peerId win.AuthorizedPeers
        match win.RemoteMappedPeer with
        | Some mp when peerIdEquals mp peerId ->
            win.RemoteMappedPeer <- None
            unmappedCount <- unmappedCount + 1
            mgr.PendingActions.Add (ActionUnmapRemoteWindow (peerId, win.Id, win.Generation, UNMAP_REASON_REVOKED))
            match primaryPhys with
            | Some phys ->
                win.CurrentOutput <- phys.Id
                win.Geometry <- clampRectToOutput win.Geometry phys
            | None -> ()
        | _ -> ()
        i <- i + 1
    match findVirtualOutputByPeer mgr peerId with
    | Some vo ->
        vo.Connected <- false
        vo.Active <- false
    | None -> ()
    match mgr.FocusMode with
    | RemoteVirtual (p, _) when peerIdEquals p peerId ->
        mgr.BarrierSerial <- mgr.BarrierSerial + 1u
        mgr.PendingActions.Add (ActionBarrierLeave (peerId, mgr.BarrierSerial))
        match primaryPhys with
        | Some phys ->
            mgr.FocusMode <- LocalPhysical phys.Id
            mgr.PointerX <- phys.Geometry.X + phys.Geometry.W / 2
            mgr.PointerY <- phys.Geometry.Y + phys.Geometry.H / 2
        | None -> ()
    | _ -> ()
    mgr.PendingActions.Add (ActionPeerRevoked peerId)
    unmappedCount

// ============================================================================
// DP <-> HDMI Physical-Monitor Input-Switch Handoff
// ============================================================================

let private performSlotHandoffToVirtual (mgr: DisplayManager) (connectorId: string) (physOut: DisplayOutput) (virtOut: DisplayOutput) (peerId: PeerId) : unit =
    let primaryPhys = findPrimaryLivePhysicalOutput mgr
    let mutable i = 0
    while i < mgr.Windows.Count do
        let win = mgr.Windows.[i]
        let onPhysSlot = outputIdEquals win.CurrentOutput physOut.Id
        let savedForSlot =
            match win.SavedPhysicalSlot with
            | Some (slot, _) when slot = connectorId -> true
            | _ -> false
        if onPhysSlot || savedForSlot then
            let slotGeom =
                match win.SavedPhysicalSlot with
                | Some (slot, g) when slot = connectorId && not onPhysSlot -> g
                | _ ->
                    win.SavedPhysicalSlot <- Some (connectorId, win.Geometry)
                    win.Geometry
            if not win.IsPowerboxOrSystem && peerSetContains peerId win.AuthorizedPeers then
                // Authorized window stays seamlessly at its exact geometry on the virtual output!
                win.Geometry <- slotGeom
                win.CurrentOutput <- virtOut.Id
                win.RemoteMappedPeer <- Some peerId
                mgr.PendingActions.Add (ActionMapRemoteWindow (peerId, win.Id, win.Generation, win.Title, win.AppId, slotGeom))
                mgr.Telemetry.HandoffAuthorizedStayed <- mgr.Telemetry.HandoffAuthorizedStayed + 1L
            else
                // Unauthorized or Powerbox window NEVER streams to peerId — evacuate cleanly to Monitor A!
                win.RemoteMappedPeer <- None
                if onPhysSlot then
                    match primaryPhys with
                    | Some physA ->
                        win.CurrentOutput <- physA.Id
                        win.Geometry <- clampRectToOutput win.Geometry physA
                    | None -> ()
                    mgr.Telemetry.HandoffUnauthorizedEvacuated <- mgr.Telemetry.HandoffUnauthorizedEvacuated + 1L
        i <- i + 1

/// Physical monitor hot-unplug (e.g. user switched Monitor B hardware input
/// from RBT-OS DisplayPort `"DP-1"` to Windows HDMI!).
let onPhysicalOutputHotUnplug (mgr: DisplayManager) (connectorId: string) : bool =
    match findPhysicalOutputByConnector mgr connectorId with
    | None -> false
    | Some physOut ->
        physOut.Connected <- false
        physOut.Active <- false
        match findVirtualOutputBySlotHint mgr connectorId with
        | Some virtOut when virtOut.Connected && virtOut.Active ->
            match virtOut.Kind with
            | VirtualRemoteOutput (peerId, _) ->
                performSlotHandoffToVirtual mgr connectorId physOut virtOut peerId
            | _ -> ()
        | _ ->
            // Paired virtual output not yet active: evacuate all windows safely
            // to Monitor A while remembering SavedPhysicalSlot so subsequent
            // virtual output activation or physical replug restores seamlessly.
            let primaryPhys = findPrimaryLivePhysicalOutput mgr
            let mutable i = 0
            while i < mgr.Windows.Count do
                let win = mgr.Windows.[i]
                if outputIdEquals win.CurrentOutput physOut.Id then
                    win.SavedPhysicalSlot <- Some (connectorId, win.Geometry)
                    win.RemoteMappedPeer <- None
                    match primaryPhys with
                    | Some physA ->
                        win.CurrentOutput <- physA.Id
                        win.Geometry <- clampRectToOutput win.Geometry physA
                    | None -> ()
                    mgr.Telemetry.HandoffUnauthorizedEvacuated <- mgr.Telemetry.HandoffUnauthorizedEvacuated + 1L
                i <- i + 1
        // If pointer was on the unplugged physical monitor, move cleanly to primary physical monitor.
        match mgr.FocusMode with
        | LocalPhysical oid when outputIdEquals oid physOut.Id ->
            match findPrimaryLivePhysicalOutput mgr with
            | Some physA ->
                mgr.FocusMode <- LocalPhysical physA.Id
                mgr.PointerX <- clampInt physA.Geometry.X (physA.Geometry.X + physA.Geometry.W - 1) mgr.PointerX
                mgr.PointerY <- clampInt physA.Geometry.Y (physA.Geometry.Y + physA.Geometry.H - 1) mgr.PointerY
            | None -> ()
        | _ -> ()
        true

/// Paired `VirtualRemoteOutput` connects/activates (e.g. `rbt-win-bridge`
/// completes Noise handshake on Windows and claims physical slot `"DP-1"`).
let activateVirtualOutput (mgr: DisplayManager) (peerId: PeerId) : bool =
    match findVirtualOutputByPeer mgr peerId with
    | None -> false
    | Some virtOut ->
        virtOut.Connected <- true
        virtOut.Active <- true
        match virtOut.Kind with
        | VirtualRemoteOutput (_, Some slotConnector) ->
            match findPhysicalOutputByConnector mgr slotConnector with
            | Some physOut when not physOut.Connected ->
                performSlotHandoffToVirtual mgr slotConnector physOut virtOut peerId
            | _ -> ()
        | _ -> ()
        true

/// Physical monitor reconnects (user switches Monitor B hardware input back
/// from Windows HDMI to RBT-OS DisplayPort `"DP-1"`!).
/// Authorized windows return locally to `"DP-1"` at exact position/size and
/// remote streaming stops; evacuated unauthorized windows also restore locally!
let onPhysicalOutputHotPlug (mgr: DisplayManager) (connectorId: string) : bool =
    match findPhysicalOutputByConnector mgr connectorId with
    | None -> false
    | Some physOut ->
        physOut.Connected <- true
        physOut.Active <- true
        let pairedVirt = findVirtualOutputBySlotHint mgr connectorId
        let mutable i = 0
        while i < mgr.Windows.Count do
            let win = mgr.Windows.[i]
            let onPairedVirt =
                match pairedVirt with
                | Some vo -> outputIdEquals win.CurrentOutput vo.Id
                | None -> false
            if onPairedVirt then
                match win.RemoteMappedPeer with
                | Some peerId ->
                    win.RemoteMappedPeer <- None
                    mgr.PendingActions.Add (ActionUnmapRemoteWindow (peerId, win.Id, win.Generation, UNMAP_REASON_HANDOFF_LOCAL))
                | None -> ()
                win.CurrentOutput <- physOut.Id
                win.SavedPhysicalSlot <- None
                mgr.Telemetry.HandoffReturnedToLocalOutput <- mgr.Telemetry.HandoffReturnedToLocalOutput + 1L
            else
                match win.SavedPhysicalSlot with
                | Some (slot, savedGeom) when slot = connectorId ->
                    win.CurrentOutput <- physOut.Id
                    win.Geometry <- savedGeom
                    win.SavedPhysicalSlot <- None
                    mgr.Telemetry.HandoffReturnedToLocalOutput <- mgr.Telemetry.HandoffReturnedToLocalOutput + 1L
                | _ -> ()
            i <- i + 1
        match pairedVirt with
        | Some vo ->
            match mgr.FocusMode with
            | RemoteVirtual (peerId, oid) when outputIdEquals oid vo.Id ->
                mgr.BarrierSerial <- mgr.BarrierSerial + 1u
                mgr.PendingActions.Add (ActionBarrierLeave (peerId, mgr.BarrierSerial))
                mgr.FocusMode <- LocalPhysical physOut.Id
                mgr.PointerX <- clampInt physOut.Geometry.X (physOut.Geometry.X + physOut.Geometry.W - 1) mgr.PointerX
                mgr.PointerY <- clampInt physOut.Geometry.Y (physOut.Geometry.Y + physOut.Geometry.H - 1) mgr.PointerY
                mgr.Telemetry.BarrierReturnsToLocal <- mgr.Telemetry.BarrierReturnsToLocal + 1L
            | _ -> ()
        | None -> ()
        true

// ============================================================================
// Barrier-Style Seamless Edge Warp & Escape Chord
// ============================================================================

let private findNeighborAcrossEdge (mgr: DisplayManager) (src: DisplayOutput) (edge: OutputEdge) : DisplayOutput option =
    // 1. Check explicit neighbor links first (preferring connected & active outputs)
    let mutable found = None
    let mutable i = 0
    while i < src.Neighbors.Count && found.IsNone do
        let e, targetId = src.Neighbors.[i]
        if e = edge then
            match findOutput mgr targetId with
            | Some cand when cand.Connected && cand.Active -> found <- Some cand
            | _ -> ()
        i <- i + 1
    // 2. Fallback: geometric shared-border match among connected & active outputs
    if found.IsNone then
        let mutable j = 0
        while j < mgr.Outputs.Count && found.IsNone do
            let cand = mgr.Outputs.[j]
            if cand.Connected && cand.Active && not (outputIdEquals cand.Id src.Id) then
                let matches =
                    match edge with
                    | Right  -> cand.Geometry.X = src.Geometry.X + src.Geometry.W
                    | Left   -> cand.Geometry.X + cand.Geometry.W = src.Geometry.X
                    | Bottom -> cand.Geometry.Y = src.Geometry.Y + src.Geometry.H
                    | Top    -> cand.Geometry.Y + cand.Geometry.H = src.Geometry.Y
                if matches then found <- Some cand
            j <- j + 1
    found

let private scaleCoord (offset: int) (srcSpan: int) (dstSpan: int) : int =
    if srcSpan <= 1 || dstSpan <= 1 then 0
    else clampInt 0 (dstSpan - 1) ((offset * dstSpan) / srcSpan)

let private warpIntoOutputFromEdge (mgr: DisplayManager) (src: DisplayOutput) (dst: DisplayOutput) (crossedEdge: OutputEdge) : int * int =
    let localX, localY =
        match crossedEdge with
        | Right  -> 1, scaleCoord (mgr.PointerY - src.Geometry.Y) src.Geometry.H dst.Geometry.H
        | Left   -> dst.Geometry.W - 2, scaleCoord (mgr.PointerY - src.Geometry.Y) src.Geometry.H dst.Geometry.H
        | Bottom -> scaleCoord (mgr.PointerX - src.Geometry.X) src.Geometry.W dst.Geometry.W, 1
        | Top    -> scaleCoord (mgr.PointerX - src.Geometry.X) src.Geometry.W dst.Geometry.W, dst.Geometry.H - 2
    mgr.PointerX <- dst.Geometry.X + localX
    mgr.PointerY <- dst.Geometry.Y + localY
    localX, localY

/// Process local pointer movement (delta dx, dy) across the unified physical +
/// virtual output space. Seamlessly warps into adjacent `VirtualRemoteOutput`s
/// when crossing a shared edge!
let moveLocalPointer (mgr: DisplayManager) (dx: int) (dy: int) (buttons: uint32) (timeMs: uint32) : PointerFocusMode =
    match mgr.FocusMode with
    | LocalPhysical curId ->
        match findOutput mgr curId with
        | None -> mgr.FocusMode
        | Some curOut ->
            let nx = mgr.PointerX + dx
            let ny = mgr.PointerY + dy
            let crossed =
                if nx >= curOut.Geometry.X + curOut.Geometry.W then Some Right
                elif nx < curOut.Geometry.X then Some Left
                elif ny >= curOut.Geometry.Y + curOut.Geometry.H then Some Bottom
                elif ny < curOut.Geometry.Y then Some Top
                else None
            match crossed with
            | Some edge ->
                match findNeighborAcrossEdge mgr curOut edge with
                | Some dst ->
                    let lx, ly = warpIntoOutputFromEdge mgr curOut dst edge
                    match dst.Kind with
                    | PhysicalOutput _ ->
                        mgr.FocusMode <- LocalPhysical dst.Id
                    | VirtualRemoteOutput (peerId, _) ->
                        mgr.BarrierSerial <- mgr.BarrierSerial + 1u
                        mgr.FocusMode <- RemoteVirtual (peerId, dst.Id)
                        mgr.Telemetry.BarrierWarpsToRemote <- mgr.Telemetry.BarrierWarpsToRemote + 1L
                        mgr.PendingActions.Add (ActionBarrierEnter (peerId, lx, ly, mgr.CurrentMods, mgr.BarrierSerial))
                | None ->
                    mgr.PointerX <- clampInt curOut.Geometry.X (curOut.Geometry.X + curOut.Geometry.W - 1) nx
                    mgr.PointerY <- clampInt curOut.Geometry.Y (curOut.Geometry.Y + curOut.Geometry.H - 1) ny
            | None ->
                mgr.PointerX <- nx
                mgr.PointerY <- ny
            mgr.FocusMode
    | RemoteVirtual (peerId, curId) ->
        match findOutput mgr curId with
        | None -> mgr.FocusMode
        | Some curOut ->
            let nx = mgr.PointerX + dx
            let ny = mgr.PointerY + dy
            let crossed =
                if nx >= curOut.Geometry.X + curOut.Geometry.W then Some Right
                elif nx < curOut.Geometry.X then Some Left
                elif ny >= curOut.Geometry.Y + curOut.Geometry.H then Some Bottom
                elif ny < curOut.Geometry.Y then Some Top
                else None
            match crossed with
            | Some edge ->
                match findNeighborAcrossEdge mgr curOut edge with
                | Some dst ->
                    let lx, ly = warpIntoOutputFromEdge mgr curOut dst edge
                    mgr.BarrierSerial <- mgr.BarrierSerial + 1u
                    mgr.PendingActions.Add (ActionBarrierLeave (peerId, mgr.BarrierSerial))
                    match dst.Kind with
                    | PhysicalOutput _ ->
                        mgr.FocusMode <- LocalPhysical dst.Id
                        mgr.Telemetry.BarrierReturnsToLocal <- mgr.Telemetry.BarrierReturnsToLocal + 1L
                    | VirtualRemoteOutput (nextPeer, _) ->
                        mgr.FocusMode <- RemoteVirtual (nextPeer, dst.Id)
                        mgr.Telemetry.BarrierWarpsToRemote <- mgr.Telemetry.BarrierWarpsToRemote + 1L
                        mgr.PendingActions.Add (ActionBarrierEnter (nextPeer, lx, ly, mgr.CurrentMods, mgr.BarrierSerial))
                | None ->
                    mgr.PointerX <- clampInt curOut.Geometry.X (curOut.Geometry.X + curOut.Geometry.W - 1) nx
                    mgr.PointerY <- clampInt curOut.Geometry.Y (curOut.Geometry.Y + curOut.Geometry.H - 1) ny
                    mgr.PendingActions.Add (ActionBarrierPointer (peerId, mgr.PointerX - curOut.Geometry.X, mgr.PointerY - curOut.Geometry.Y, buttons, timeMs))
            | None ->
                mgr.PointerX <- nx
                mgr.PointerY <- ny
                mgr.PendingActions.Add (ActionBarrierPointer (peerId, mgr.PointerX - curOut.Geometry.X, mgr.PointerY - curOut.Geometry.Y, buttons, timeMs))
            mgr.FocusMode

/// Process local physical keyboard input.
/// When Barrier focus is on a `VirtualRemoteOutput`, keys route to the remote
/// peer EXCEPT the strict escape chord (`Ctrl+Alt+Escape` or `Ctrl+Alt+ScrollLock`),
/// which is intercepted locally and immediately returns focus to Monitor A!
let sendLocalKey (mgr: DisplayManager) (keycode: uint32) (pressed: bool) (mods: uint32) (timeMs: uint32) : PointerFocusMode =
    mgr.CurrentMods <- mods
    let isEscapeChord =
        pressed
        && (mods &&& (MOD_CTRL ||| MOD_ALT)) = (MOD_CTRL ||| MOD_ALT)
        && (keycode = KEY_ESCAPE || keycode = KEY_SCROLLLOCK)
    match mgr.FocusMode with
    | RemoteVirtual (peerId, _) ->
        if isEscapeChord then
            mgr.BarrierSerial <- mgr.BarrierSerial + 1u
            mgr.PendingActions.Add (ActionBarrierLeave (peerId, mgr.BarrierSerial))
            mgr.Telemetry.EscapeChordReturns <- mgr.Telemetry.EscapeChordReturns + 1L
            mgr.Telemetry.BarrierReturnsToLocal <- mgr.Telemetry.BarrierReturnsToLocal + 1L
            match findPrimaryLivePhysicalOutput mgr with
            | Some physA ->
                mgr.FocusMode <- LocalPhysical physA.Id
                mgr.PointerX <- physA.Geometry.X + physA.Geometry.W / 2
                mgr.PointerY <- physA.Geometry.Y + physA.Geometry.H / 2
            | None -> ()
            mgr.FocusMode
        else
            mgr.PendingActions.Add (ActionBarrierKey (peerId, keycode, pressed, mods, timeMs))
            mgr.FocusMode
    | LocalPhysical _ -> mgr.FocusMode

// ============================================================================
// Zero-Trust Input Confinement (Remote Peer -> RBT-OS Compositor)
// ============================================================================

let isReservedGlobalHotkey (keycode: uint32) (mods: uint32) : bool =
    let hasSuper = (mods &&& MOD_SUPER) <> 0u
    let hasCtrlAlt = (mods &&& (MOD_CTRL ||| MOD_ALT)) = (MOD_CTRL ||| MOD_ALT)
    let hasAlt = (mods &&& MOD_ALT) <> 0u
    (hasSuper && (keycode = KEY_L || keycode = KEY_SPACE || keycode = KEY_ESCAPE))
    || (hasCtrlAlt && (keycode = KEY_DELETE || keycode = KEY_ESCAPE || keycode = KEY_SCROLLLOCK))
    || (hasAlt && keycode = KEY_TAB)

let private validateAuthorizedRemoteWindow (mgr: DisplayManager) (fromPeer: PeerId) (rawWid: int64) (gen: int64) : Result<ManagedWindow, string> =
    match findWindow mgr (WindowId rawWid) with
    | None ->
        mgr.Telemetry.RejectedUnauthorizedWindowInput <- mgr.Telemetry.RejectedUnauthorizedWindowInput + 1L
        Result.Error "remote_input_unknown_window"
    | Some win ->
        if win.IsPowerboxOrSystem then
            mgr.Telemetry.RejectedPowerboxSpoofs <- mgr.Telemetry.RejectedPowerboxSpoofs + 1L
            Result.Error "remote_input_powerbox_forbidden"
        elif win.Generation <> gen then
            mgr.Telemetry.RejectedStaleGenerationInput <- mgr.Telemetry.RejectedStaleGenerationInput + 1L
            Result.Error "remote_input_stale_generation"
        elif not (peerSetContains fromPeer win.AuthorizedPeers) then
            mgr.Telemetry.RejectedUnauthorizedWindowInput <- mgr.Telemetry.RejectedUnauthorizedWindowInput + 1L
            Result.Error "remote_input_window_not_authorized"
        else
            match win.RemoteMappedPeer with
            | Some mappedPeer when peerIdEquals mappedPeer fromPeer -> Result.Ok win
            | _ ->
                mgr.Telemetry.RejectedUnauthorizedWindowInput <- mgr.Telemetry.RejectedUnauthorizedWindowInput + 1L
                Result.Error "remote_input_window_not_mapped_on_peer"

/// Confined remote input handler:
///   - Remote peer can ONLY inject pointer/key/resize/close targeting a window
///     currently authorized AND mapped on its own `VirtualRemoteOutput`, OR
///     trigger a valid `EdgeReturn` back to physical Monitor A while holding
///     Barrier focus.
///   - Global hotkeys, Powerbox spoofs, unauthorized window targets, stale
///     generations, and ambient clipboard reads are rejected FAIL-CLOSED!
let handleRemotePeerMessage (mgr: DisplayManager) (fromPeer: PeerId) (msg: PeerToHostMsg) : Result<unit, string> =
    match findVirtualOutputByPeer mgr fromPeer with
    | None ->
        mgr.Telemetry.RejectedUnauthorizedWindowInput <- mgr.Telemetry.RejectedUnauthorizedWindowInput + 1L
        Result.Error "remote_peer_unknown"
    | Some virtOut when not virtOut.Connected || not virtOut.Active ->
        mgr.Telemetry.RejectedUnauthorizedWindowInput <- mgr.Telemetry.RejectedUnauthorizedWindowInput + 1L
        Result.Error "remote_peer_inactive"
    | Some virtOut ->
        match msg with
        | PeerHello _ -> Result.Ok ()
        | WindowFrameAck _ -> Result.Ok ()
        | EdgeReturn (edge, offsetCoord, _timeMs) ->
            match mgr.FocusMode with
            | RemoteVirtual (activePeer, _) when peerIdEquals activePeer fromPeer ->
                match findNeighborAcrossEdge mgr virtOut edge with
                | Some dst ->
                    match dst.Kind with
                    | PhysicalOutput _ ->
                        mgr.BarrierSerial <- mgr.BarrierSerial + 1u
                        mgr.PendingActions.Add (ActionBarrierLeave (fromPeer, mgr.BarrierSerial))
                        mgr.FocusMode <- LocalPhysical dst.Id
                        let lx, ly =
                            match edge with
                            | Left   -> dst.Geometry.W - 2, scaleCoord offsetCoord virtOut.Geometry.H dst.Geometry.H
                            | Right  -> 1, scaleCoord offsetCoord virtOut.Geometry.H dst.Geometry.H
                            | Top    -> scaleCoord offsetCoord virtOut.Geometry.W dst.Geometry.W, dst.Geometry.H - 2
                            | Bottom -> scaleCoord offsetCoord virtOut.Geometry.W dst.Geometry.W, 1
                        mgr.PointerX <- dst.Geometry.X + lx
                        mgr.PointerY <- dst.Geometry.Y + ly
                        mgr.Telemetry.BarrierReturnsToLocal <- mgr.Telemetry.BarrierReturnsToLocal + 1L
                        Result.Ok ()
                    | VirtualRemoteOutput _ ->
                        mgr.Telemetry.RejectedForeignEdgeReturn <- mgr.Telemetry.RejectedForeignEdgeReturn + 1L
                        Result.Error "edge_return_target_not_physical"
                | None ->
                    mgr.Telemetry.RejectedForeignEdgeReturn <- mgr.Telemetry.RejectedForeignEdgeReturn + 1L
                    Result.Error "edge_return_no_neighbor"
            | _ ->
                mgr.Telemetry.RejectedForeignEdgeReturn <- mgr.Telemetry.RejectedForeignEdgeReturn + 1L
                Result.Error "edge_return_peer_lacks_focus"
        | WindowPointer (wid, gen, lx, ly, btns, timeMs) ->
            match validateAuthorizedRemoteWindow mgr fromPeer wid gen with
            | Result.Error e -> Result.Error e
            | Result.Ok win ->
                let cx = clampInt 0 (max 0 (win.Geometry.W - 1)) lx
                let cy = clampInt 0 (max 0 (win.Geometry.H - 1)) ly
                win.LastInputEvents <- win.LastInputEvents + 1L
                mgr.Telemetry.AcceptedRemoteWindowInputs <- mgr.Telemetry.AcceptedRemoteWindowInputs + 1L
                match win.SurfaceHost with
                | Some sh -> pushHostEvent sh (Pointer (cx, cy, btns, timeMs)) |> ignore
                | None -> ()
                Result.Ok ()
        | WindowKey (wid, gen, keycode, pressed, mods, timeMs) ->
            if isReservedGlobalHotkey keycode mods then
                mgr.Telemetry.RejectedGlobalHotkeys <- mgr.Telemetry.RejectedGlobalHotkeys + 1L
                Result.Error "remote_global_hotkey_forbidden"
            else
                match validateAuthorizedRemoteWindow mgr fromPeer wid gen with
                | Result.Error e -> Result.Error e
                | Result.Ok win ->
                    win.LastInputEvents <- win.LastInputEvents + 1L
                    mgr.Telemetry.AcceptedRemoteWindowInputs <- mgr.Telemetry.AcceptedRemoteWindowInputs + 1L
                    match win.SurfaceHost with
                    | Some sh -> pushHostEvent sh (Key (keycode, pressed, mods, timeMs)) |> ignore
                    | None -> ()
                    Result.Ok ()
        | WindowResizeRequest (wid, gen, w, h) ->
            match validateAuthorizedRemoteWindow mgr fromPeer wid gen with
            | Result.Error e -> Result.Error e
            | Result.Ok win ->
                if w < 64 || h < 64 || w > 8192 || h > 4320 then
                    Result.Error "remote_resize_bounds_invalid"
                else
                    win.Geometry <- { win.Geometry with W = w; H = h }
                    win.LastInputEvents <- win.LastInputEvents + 1L
                    mgr.Telemetry.AcceptedRemoteWindowInputs <- mgr.Telemetry.AcceptedRemoteWindowInputs + 1L
                    match win.SurfaceHost with
                    | Some sh -> pushHostEvent sh (Configure (uint32 (win.LastInputEvents &&& 0xFFFFFFFFL), w, h, true)) |> ignore
                    | None -> ()
                    Result.Ok ()
        | WindowCloseRequest (wid, gen) ->
            match validateAuthorizedRemoteWindow mgr fromPeer wid gen with
            | Result.Error e -> Result.Error e
            | Result.Ok win ->
                win.LastInputEvents <- win.LastInputEvents + 1L
                mgr.Telemetry.AcceptedRemoteWindowInputs <- mgr.Telemetry.AcceptedRemoteWindowInputs + 1L
                match win.SurfaceHost with
                | Some sh -> pushHostEvent sh CloseRequested |> ignore
                | None -> ()
                Result.Ok ()
        | ClipboardPasteRequest _ ->
            // Ambient/unapproved clipboard reads are NEVER handled by VirtualDisplay;
            // explicit single-shot paste tickets are gated inside RemoteWinBridge!
            mgr.Telemetry.RejectedAmbientClipboard <- mgr.Telemetry.RejectedAmbientClipboard + 1L
            Result.Error "remote_ambient_clipboard_forbidden"
        | GlobalHotkeyAttempt _ ->
            mgr.Telemetry.RejectedGlobalHotkeys <- mgr.Telemetry.RejectedGlobalHotkeys + 1L
            Result.Error "remote_global_hotkey_forbidden"
        | PowerboxSpoofAttempt _ ->
            mgr.Telemetry.RejectedPowerboxSpoofs <- mgr.Telemetry.RejectedPowerboxSpoofs + 1L
            Result.Error "remote_powerbox_spoof_forbidden"
