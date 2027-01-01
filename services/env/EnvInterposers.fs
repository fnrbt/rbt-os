module EnvInterposers

// Compositional Recursive Environment Interposers & Protocol-Speaking
// Capability Ports for RBT-OS Settings.
//
// Strictly adheres to os/ARCHITECTURE.md:
//   - Zero ambient authority, zero mutable globals, zero `if isNested` checks.
//   - Every Environment composes its parent's capabilities identically:
//       * BacklightSurfaceInterposer : BacklightCap -> BacklightCap + SurfaceCap
//       * AudioGainInterposer        : AudioControlCap -> AudioControlCap + AudioStream
//       * NetSwitchInterposer        : NetDataPort -> NetDataPort + VpnControlCap
//       * ThemeScopeInterposer       : ThemeControlCap -> ThemeControlCap
//       * MemBudgetScopeInterposer   : MemBudgetScope -> MemBudgetScope
//   - Every capability speaks Rbt.Contracts protocol DUs and supports live
//     revocation with fail-closed semantics.

open System.Collections.Generic

// ── Instance-local off-heap SharedBuffer string table ────────────────────

type BufStore() =
    let items = ResizeArray<string>()
    member _.Alloc(text: string) : Wire.SharedBuffer =
        items.Add text
        Wire.wrapBuffer items.Count
    member _.Read(buf: Wire.SharedBuffer) : string =
        let idx = Wire.handle buf - 1
        if idx >= 0 && idx < items.Count then items.[idx] else ""

// ── Live revocation gate (per-capability, never global) ──────────────────

type CapGate() =
    let mutable revoked = false
    let listeners = ResizeArray<unit -> unit>()
    member _.IsLive() = not revoked
    member _.Revoke() =
        if not revoked then
            revoked <- true
            let snapshot = listeners.ToArray()
            for fn in snapshot do fn ()
    member _.OnRevoke(fn: unit -> unit) =
        if revoked then fn ()
        else listeners.Add fn

// ── Composable network packet & routing types ────────────────────────────

type NetPacket =
    { Id: int
      Origin: string
      Dst: string
      Proto: string
      Payload: string
      EncapHops: string list
      Encrypted: bool }

type NetRouteMode =
    | Direct
    | WireGuard of tunnelId: int * label: string * endpoint: string
    | Proxy of label: string * host: string
    | Offline

type VpnTrafficStats =
    { Forwarded: int
      BlockedFailClosed: int
      LeakedPlaintext: int }

type NetDataPort =
    { SendPacket: NetPacket -> Net.TxStatus
      ActiveHops: unit -> string list
      IsOnline: unit -> bool
      NetDataCap: Net.INetData }

// ── Control-plane capability port records (all speaking Rbt.Contracts) ───

type DisplayControlCap =
    { Send: Display.ControlRequest -> Display.ControlResponse list
      IsLive: unit -> bool
      Revoke: unit -> unit
      OnRevoke: (unit -> unit) -> unit }

type BacklightCap =
    { Send: Backlight.Request -> Backlight.Response
      EffectivePermille: unit -> int
      IsLive: unit -> bool
      Revoke: unit -> unit
      OnRevoke: (unit -> unit) -> unit }

type AudioControlCap =
    { Send: AudioControl.Request -> AudioControl.Response list
      ReadLabel: Wire.SharedBuffer -> string
      EffectiveGainPermille: unit -> int
      IsEffectivelyMuted: unit -> bool
      IsLive: unit -> bool
      Revoke: unit -> unit
      OnRevoke: (unit -> unit) -> unit }

type VpnControlCap =
    { Send: Vpn.ControlRequest -> Vpn.ControlResponse list
      ReadLabel: Wire.SharedBuffer -> string
      GetRouteMode: unit -> NetRouteMode
      SetRouteMode: NetRouteMode -> bool
      GetHopChain: unit -> string list
      KillTunnel: int -> unit
      Stats: unit -> VpnTrafficStats
      IsLive: unit -> bool
      Revoke: unit -> unit
      OnRevoke: (unit -> unit) -> unit }

type WifiControlCap =
    { Send: Net.WifiRequest -> Net.WifiResponse list
      ReadLabel: Wire.SharedBuffer -> string
      IsLive: unit -> bool
      Revoke: unit -> unit
      OnRevoke: (unit -> unit) -> unit }

type BtControlCap =
    { Send: Bluetooth.ControlRequest -> Bluetooth.ControlResponse list
      ReadLabel: Wire.SharedBuffer -> string
      IsLive: unit -> bool
      Revoke: unit -> unit
      OnRevoke: (unit -> unit) -> unit }

type BatteryCap =
    { Send: Battery.Request -> Battery.Response
      IsLive: unit -> bool
      Revoke: unit -> unit
      OnRevoke: (unit -> unit) -> unit }

type PowerPolicyCap =
    { Send: PowerPolicy.Request -> PowerPolicy.Response
      IsLive: unit -> bool
      Revoke: unit -> unit
      OnRevoke: (unit -> unit) -> unit }

type ThemeControlCap =
    { Read: Theme.ReadRequest -> Theme.ReadResponse
      Write: Theme.ControlRequest -> Theme.ControlResponse
      OnChange: (Theme.ThemeSpec -> unit) -> unit
      IsLive: unit -> bool
      Revoke: unit -> unit
      OnRevoke: (unit -> unit) -> unit }

type InputPrefsCap =
    { Send: InputPrefs.Request -> InputPrefs.Response
      IsLive: unit -> bool
      Revoke: unit -> unit
      OnRevoke: (unit -> unit) -> unit }

type ClipboardChooserCap =
    { Send: Clipboard.ChooserRequest -> Clipboard.ChooserResponse list
      ReadPreview: Wire.SharedBuffer -> string
      IsLive: unit -> bool
      Revoke: unit -> unit
      OnRevoke: (unit -> unit) -> unit }

type NotifyControlCap =
    { Send: Notify.ControlRequest -> Notify.ControlResponse list
      ReadBody: Wire.SharedBuffer -> string
      IsLive: unit -> bool
      Revoke: unit -> unit
      OnRevoke: (unit -> unit) -> unit }

type GrantAuditCap =
    { Send: GrantAudit.Request -> GrantAudit.Response list
      ReadLabel: Wire.SharedBuffer -> string
      IsLive: unit -> bool
      Revoke: unit -> unit
      OnRevoke: (unit -> unit) -> unit }

type CompartmentControlCap =
    { Send: Compartment.ControlRequest -> Compartment.ControlResponse list
      ReadLabel: Wire.SharedBuffer -> string
      IsLive: unit -> bool
      Revoke: unit -> unit
      OnRevoke: (unit -> unit) -> unit }

type GenerationControlCap =
    { Send: GenerationControl.Request -> GenerationControl.Response list
      ReadLabel: Wire.SharedBuffer -> string
      IsLive: unit -> bool
      Revoke: unit -> unit
      OnRevoke: (unit -> unit) -> unit }

type VolumeControlCap =
    { Send: Volume.ControlRequest -> Volume.ControlResponse list
      ReadLabel: Wire.SharedBuffer -> string
      IsLive: unit -> bool
      Revoke: unit -> unit
      OnRevoke: (unit -> unit) -> unit }

type DeviceWatchCap =
    { Send: DeviceWatch.WatchRequest -> DeviceWatch.WatchEvent list
      ReadMeta: Wire.SharedBuffer -> string
      IsLive: unit -> bool
      Revoke: unit -> unit
      OnRevoke: (unit -> unit) -> unit }

type ClockControlCap =
    { Send: ClockControl.Request -> ClockControl.Response
      ReadTzName: Wire.SharedBuffer -> string
      IsLive: unit -> bool
      Revoke: unit -> unit
      OnRevoke: (unit -> unit) -> unit }

/// Optional control-plane capability bundle handed to SettingsApp.
/// Settings has zero ambient authority: every `None` (or revoked) entry simply
/// omits that category from the UI.
type SettingsCaps =
    { Display: DisplayControlCap option
      Backlight: BacklightCap option
      Audio: AudioControlCap option
      Vpn: VpnControlCap option
      Wifi: WifiControlCap option
      Bluetooth: BtControlCap option
      Battery: BatteryCap option
      PowerPolicy: PowerPolicyCap option
      Theme: ThemeControlCap option
      InputPrefs: InputPrefsCap option
      Clipboard: ClipboardChooserCap option
      Notify: NotifyControlCap option
      GrantAudit: GrantAuditCap option
      Compartment: CompartmentControlCap option
      Generation: GenerationControlCap option
      Volume: VolumeControlCap option
      DeviceWatch: DeviceWatchCap option
      Clock: ClockControlCap option }

module SettingsCaps =
    let empty : SettingsCaps =
        { Display = None
          Backlight = None
          Audio = None
          Vpn = None
          Wifi = None
          Bluetooth = None
          Battery = None
          PowerPolicy = None
          Theme = None
          InputPrefs = None
          Clipboard = None
          Notify = None
          GrantAudit = None
          Compartment = None
          Generation = None
          Volume = None
          DeviceWatch = None
          Clock = None }

// ============================================================================
// 1. BacklightSurfaceInterposer (Backlight.protocol.fs + SurfaceCap dim shader)
// ============================================================================

/// Scale premultiplied BGRA8888 pixels by `permille` (0..1000) while preserving
/// the alpha channel. Used identically by any compositor applying a child
/// Environment's BacklightSurfaceInterposer luminance multiplier.
let applySurfaceLuminance (permille: int) (src: uint32[]) (dst: uint32[]) : unit =
    let p = if permille < 0 then 0 elif permille > 1000 then 1000 else permille
    let n = min src.Length dst.Length
    for i = 0 to n - 1 do
        let px = src.[i]
        let b = (int (px &&& 0xFFu) * p + 500) / 1000
        let g = (int ((px >>> 8) &&& 0xFFu) * p + 500) / 1000
        let r = (int ((px >>> 16) &&& 0xFFu) * p + 500) / 1000
        let a = px &&& 0xFF000000u
        dst.[i] <- uint32 b ||| (uint32 g <<< 8) ||| (uint32 r <<< 16) ||| a

/// Root hardware backlight panel provider (speaks Backlight.protocol.fs).
let createHardwareBacklight (initialPermille: uint16) (maxNits: uint16) : BacklightCap =
    let gate = CapGate()
    let mutable level = if initialPermille > 1000us then 1000us else initialPermille
    let send (req: Backlight.Request) : Backlight.Response =
        if not (gate.IsLive()) then Backlight.Response.Ack Backlight.BacklightError.Denied
        else
            match req with
            | Backlight.Request.Get -> Backlight.Response.Value (level, maxNits)
            | Backlight.Request.Set p ->
                if p > 1000us then Backlight.Response.Ack Backlight.BacklightError.OutOfRange
                else
                    level <- p
                    Backlight.Response.Ack Backlight.BacklightError.Ok
    { Send = send
      EffectivePermille = fun () -> if gate.IsLive() then int level else 0
      IsLive = gate.IsLive
      Revoke = gate.Revoke
      OnRevoke = gate.OnRevoke }

/// Compositional Backlight interposer over ANY parent BacklightCap.
/// Applies local luminance multiplier `innerPermille / 1000` to the child's
/// SurfaceCap pixels; effective physical luminance composes multiplicatively
/// as `outerPermille * innerPermille / 1000` across arbitrary nesting depths.
type BacklightSurfaceInterposer(parent: BacklightCap, initialPermille: uint16) =
    let gate = CapGate()
    let mutable innerPermille = if initialPermille > 1000us then 1000us else initialPermille

    let parentNits () =
        match parent.Send Backlight.Request.Get with
        | Backlight.Response.Value (_, nits) -> nits
        | _ -> 400us

    let effective () =
        if not (gate.IsLive()) || not (parent.IsLive()) then 0
        else (parent.EffectivePermille () * int innerPermille) / 1000

    let send (req: Backlight.Request) : Backlight.Response =
        if not (gate.IsLive()) || not (parent.IsLive()) then
            Backlight.Response.Ack Backlight.BacklightError.Denied
        else
            match req with
            | Backlight.Request.Get ->
                let effNits = uint16 ((int (parentNits ()) * parent.EffectivePermille ()) / 1000)
                Backlight.Response.Value (innerPermille, effNits)
            | Backlight.Request.Set p ->
                if p > 1000us then Backlight.Response.Ack Backlight.BacklightError.OutOfRange
                else
                    innerPermille <- p
                    Backlight.Response.Ack Backlight.BacklightError.Ok

    let cap : BacklightCap =
        { Send = send
          EffectivePermille = effective
          IsLive = fun () -> gate.IsLive() && parent.IsLive()
          Revoke = gate.Revoke
          OnRevoke = gate.OnRevoke }

    member _.Cap = cap
    member _.LocalPermille() = innerPermille
    member _.EffectivePermille() = effective ()
    member _.ApplyLocalToSurface(src: uint32[], dst: uint32[]) =
        applySurfaceLuminance (int innerPermille) src dst
    member _.ApplyEffectiveToSurface(src: uint32[], dst: uint32[]) =
        applySurfaceLuminance (effective ()) src dst

// ============================================================================
// 2. AudioGainInterposer (AudioControl.protocol.fs + AudioStream.protocol.fs)
// ============================================================================

type private MutableEndpoint =
    { Info: AudioControl.EndpointInfo
      Label: string
      mutable VolumePermille: uint16
      mutable Muted: bool
      mutable IsDefault: bool }

type private MutableStream =
    { StreamId: int
      EndpointId: int
      IsPlayback: bool
      Label: string
      mutable GainPermille: uint16
      mutable Muted: bool
      mutable Active: bool }

/// Root hardware audio mixer provider speaking AudioControl.protocol.fs.
let createHardwareAudio
    (endpoints: (int * AudioControl.EndpointKind * string * uint16 * bool * bool) list)
    (streams: (int * int * string * uint16 * bool) list)
    : AudioControlCap =
    let gate = CapGate()
    let store = BufStore()
    let eps = ResizeArray<MutableEndpoint>()
    for (id, kind, label, vol, muted, isDef) in endpoints do
        let info : AudioControl.EndpointInfo =
            { Id = id
              Kind = kind
              IsOutput = true
              IsDefault = isDef
              Jack = AudioControl.JackState.Plugged
              VolumePermille = vol
              Muted = muted }
        eps.Add { Info = info; Label = label; VolumePermille = vol; Muted = muted; IsDefault = isDef }
    let sts = ResizeArray<MutableStream>()
    for (sid, eid, label, gain, muted) in streams do
        sts.Add
            { StreamId = sid
              EndpointId = eid
              IsPlayback = true
              Label = label
              GainPermille = gain
              Muted = muted
              Active = true }

    let defaultEp () =
        let mutable found = None
        for ep in eps do
            if ep.IsDefault then found <- Some ep
        match found with
        | Some e -> Some e
        | None when eps.Count > 0 -> Some eps.[0]
        | _ -> None

    let effectiveGain () =
        if not (gate.IsLive()) then 0
        else
            match defaultEp () with
            | Some ep when not ep.Muted -> int ep.VolumePermille
            | _ -> 0

    let isMuted () =
        if not (gate.IsLive()) then true
        else
            match defaultEp () with
            | Some ep -> ep.Muted
            | None -> true

    let send (req: AudioControl.Request) : AudioControl.Response list =
        if not (gate.IsLive()) then [ AudioControl.Response.Ack AudioControl.ControlError.Denied ]
        else
            match req with
            | AudioControl.Request.ListEndpoints ->
                let total = eps.Count
                [ for i = 0 to total - 1 do
                    let ep = eps.[i]
                    let info =
                        { ep.Info with
                            IsDefault = ep.IsDefault
                            VolumePermille = ep.VolumePermille
                            Muted = ep.Muted }
                    yield AudioControl.Response.Endpoint (i, total, info, store.Alloc ep.Label) ]
            | AudioControl.Request.SetDefault eid ->
                let mutable matched = false
                for ep in eps do
                    if ep.Info.Id = eid then matched <- true
                if not matched then [ AudioControl.Response.Ack AudioControl.ControlError.NotFound ]
                else
                    for ep in eps do ep.IsDefault <- (ep.Info.Id = eid)
                    [ AudioControl.Response.Ack AudioControl.ControlError.Ok ]
            | AudioControl.Request.SetVolume (eid, permille, muted) ->
                let clamped = if permille > 1000us then 1000us else permille
                let mutable found = None
                for ep in eps do
                    if ep.Info.Id = eid then
                        ep.VolumePermille <- clamped
                        ep.Muted <- muted
                        found <- Some ep
                match found with
                | Some ep ->
                    [ AudioControl.Response.Changed (eid, ep.Info.Kind, ep.Info.Jack, clamped, muted)
                      AudioControl.Response.Ack AudioControl.ControlError.Ok ]
                | None -> [ AudioControl.Response.Ack AudioControl.ControlError.NotFound ]
            | AudioControl.Request.ListStreams ->
                let total = sts.Count
                [ for i = 0 to total - 1 do
                    let s = sts.[i]
                    let info : AudioControl.StreamSummary =
                        { StreamId = s.StreamId
                          EndpointId = s.EndpointId
                          IsPlayback = s.IsPlayback
                          GainPermille = s.GainPermille
                          Muted = s.Muted
                          Active = s.Active }
                    yield AudioControl.Response.Stream (i, total, info, store.Alloc s.Label) ]
            | AudioControl.Request.SetStreamGain (sid, permille, muted) ->
                let clamped = if permille > 1000us then 1000us else permille
                let mutable ok = false
                for s in sts do
                    if s.StreamId = sid then
                        s.GainPermille <- clamped
                        s.Muted <- muted
                        ok <- true
                [ AudioControl.Response.Ack (if ok then AudioControl.ControlError.Ok else AudioControl.ControlError.NotFound) ]

    { Send = send
      ReadLabel = store.Read
      EffectiveGainPermille = effectiveGain
      IsEffectivelyMuted = isMuted
      IsLive = gate.IsLive
      Revoke = gate.Revoke
      OnRevoke = gate.OnRevoke }

/// Compositional AudioGainInterposer over ANY parent AudioControlCap.
/// Composes `effectiveGain = outerGain * innerGain / 1000` with independent mute:
///   - Parent mute silences both parent and child.
///   - Child mute silences ONLY the child.
type AudioGainInterposer
    (parent: AudioControlCap,
     endpointLabel: string,
     initialPermille: uint16,
     initialStreams: (int * string * uint16 * bool) list) =
    let gate = CapGate()
    let store = BufStore()
    let mutable localPermille = if initialPermille > 1000us then 1000us else initialPermille
    let mutable localMuted = false
    let mutable streamRunning = false
    let mutable submittedFrames = 0L
    let streams = ResizeArray<MutableStream>()
    do
        for (sid, label, gain, muted) in initialStreams do
            streams.Add
                { StreamId = sid
                  EndpointId = 0
                  IsPlayback = true
                  Label = label
                  GainPermille = gain
                  Muted = muted
                  Active = true }

    let isMuted () =
        not (gate.IsLive()) || not (parent.IsLive()) || parent.IsEffectivelyMuted () || localMuted

    let effectiveGain () =
        if isMuted () then 0
        else (parent.EffectiveGainPermille () * int localPermille) / 1000

    let effectiveStreamGain (sid: int) =
        if isMuted () then 0
        else
            let mutable g = 1000
            let mutable m = false
            for s in streams do
                if s.StreamId = sid then
                    g <- int s.GainPermille
                    m <- s.Muted
            if m then 0 else (effectiveGain () * g) / 1000

    let send (req: AudioControl.Request) : AudioControl.Response list =
        if not (gate.IsLive()) || not (parent.IsLive()) then
            [ AudioControl.Response.Ack AudioControl.ControlError.Denied ]
        else
            match req with
            | AudioControl.Request.ListEndpoints ->
                let info : AudioControl.EndpointInfo =
                    { Id = 0
                      Kind = AudioControl.EndpointKind.Speaker
                      IsOutput = true
                      IsDefault = true
                      Jack = AudioControl.JackState.Plugged
                      VolumePermille = localPermille
                      Muted = localMuted }
                [ AudioControl.Response.Endpoint (0, 1, info, store.Alloc endpointLabel) ]
            | AudioControl.Request.SetDefault eid ->
                [ AudioControl.Response.Ack (if eid = 0 then AudioControl.ControlError.Ok else AudioControl.ControlError.NotFound) ]
            | AudioControl.Request.SetVolume (eid, permille, muted) ->
                if eid <> 0 then [ AudioControl.Response.Ack AudioControl.ControlError.NotFound ]
                else
                    localPermille <- if permille > 1000us then 1000us else permille
                    localMuted <- muted
                    [ AudioControl.Response.Changed (0, AudioControl.EndpointKind.Speaker, AudioControl.JackState.Plugged, localPermille, localMuted)
                      AudioControl.Response.Ack AudioControl.ControlError.Ok ]
            | AudioControl.Request.ListStreams ->
                let total = streams.Count
                [ for i = 0 to total - 1 do
                    let s = streams.[i]
                    let info : AudioControl.StreamSummary =
                        { StreamId = s.StreamId
                          EndpointId = s.EndpointId
                          IsPlayback = s.IsPlayback
                          GainPermille = s.GainPermille
                          Muted = s.Muted
                          Active = s.Active }
                    yield AudioControl.Response.Stream (i, total, info, store.Alloc s.Label) ]
            | AudioControl.Request.SetStreamGain (sid, permille, muted) ->
                let clamped = if permille > 1000us then 1000us else permille
                let mutable ok = false
                for s in streams do
                    if s.StreamId = sid then
                        s.GainPermille <- clamped
                        s.Muted <- muted
                        ok <- true
                [ AudioControl.Response.Ack (if ok then AudioControl.ControlError.Ok else AudioControl.ControlError.NotFound) ]

    let controlCap : AudioControlCap =
        { Send = send
          ReadLabel = store.Read
          EffectiveGainPermille = effectiveGain
          IsEffectivelyMuted = isMuted
          IsLive = fun () -> gate.IsLive() && parent.IsLive()
          Revoke = gate.Revoke
          OnRevoke = gate.OnRevoke }

    let streamCap =
        { new AudioStream.IAudioStream with
            member _.Start() = streamRunning <- true
            member _.Stop() = streamRunning <- false
            member _.SetGain(permille, muted) =
                localPermille <- if permille > 1000us then 1000us else permille
                localMuted <- muted
            member _.SubmitPcm(frames, _seq, _pcm) =
                if streamRunning && not (isMuted ()) then
                    submittedFrames <- submittedFrames + int64 frames }

    member _.ControlCap = controlCap
    member _.StreamCap = streamCap
    member _.LocalPermille() = localPermille
    member _.LocalMuted() = localMuted
    member _.EffectiveGainPermille() = effectiveGain ()
    member _.EffectiveStreamGainPermille(sid: int) = effectiveStreamGain sid
    member _.SubmittedFrames() = submittedFrames
    member _.ScalePcmS16(samples: int16[]) : int16[] =
        let g = effectiveGain ()
        let out = Array.zeroCreate<int16> samples.Length
        for i = 0 to samples.Length - 1 do
            out.[i] <- int16 ((int samples.[i] * g) / 1000)
        out

// ============================================================================
// 3. NetSwitchInterposer (Vpn.protocol.fs + Composable NetCap -> NetCap)
// ============================================================================

/// Leaf physical NIC packet sink (records delivered packets for audit/testing).
type PhysicalNic(nicName: string) =
    let delivered = ResizeArray<NetPacket>()
    let mutable online = true
    let mutable txFrames = 0

    let sendPacket (pkt: NetPacket) : Net.TxStatus =
        if not online then Net.TxStatus.LinkDown
        else
            delivered.Add pkt
            txFrames <- txFrames + 1
            Net.TxStatus.Sent

    let netData =
        { new Net.INetData with
            member _.SubmitRx(_cap, _frame) = ()
            member _.SubmitTx(_off, _len, _csum, _frame) = txFrames <- txFrames + 1 }

    let port : NetDataPort =
        { SendPacket = sendPacket
          ActiveHops = fun () -> if online then [ nicName ] else [ nicName + " (down)" ]
          IsOnline = fun () -> online
          NetDataCap = netData }

    member _.Name = nicName
    member _.Port = port
    member _.Delivered = delivered
    member _.SetOnline(v: bool) = online <- v
    member _.PlaintextCount() =
        let mutable n = 0
        for p in delivered do if not p.Encrypted then n <- n + 1
        n

type private TunnelRecord =
    { TunnelId: int
      Label: string
      Kind: Vpn.TunnelKind
      Endpoint: string
      mutable State: Vpn.TunnelState
      mutable HandshakeAgeSec: int
      mutable RxBytes: int64
      mutable TxBytes: int64
      mutable Killed: bool }

/// Compositional NetSwitchInterposer implementing `Vpn.protocol.fs` over ANY
/// upstream `NetDataPort`.
///
/// Key invariants:
///   - Zero `if isNested` checks: stacking Root VPN-1 + Nested VPN-2 produces
///     automatic double-hop encapsulation (`Browser -> VPN-2 -> VPN-1 -> NIC`).
///   - Fail-closed kill switch: when a tunnel is selected/enabled and dies
///     (`KillTunnel` -> `TunnelState.Failed`), the switch NEVER falls back to
///     plaintext `Direct` routing (`LeakedPlaintext = 0` strictly!).
type NetSwitchInterposer(upstream: NetDataPort, initialTunnels: (int * string * Vpn.TunnelKind * string) list) =
    let gate = CapGate()
    let store = BufStore()
    let tunnels = ResizeArray<TunnelRecord>()
    let mutable mode = NetRouteMode.Direct
    let mutable forwarded = 0
    let mutable blockedFailClosed = 0
    let mutable leakedPlaintext = 0
    do
        for (tid, label, kind, endpoint) in initialTunnels do
            tunnels.Add
                { TunnelId = tid
                  Label = label
                  Kind = kind
                  Endpoint = endpoint
                  State = Vpn.TunnelState.Down
                  HandshakeAgeSec = 0
                  RxBytes = 0L
                  TxBytes = 0L
                  Killed = false }

    let findTunnel (tid: int) =
        let mutable found = None
        for t in tunnels do if t.TunnelId = tid then found <- Some t
        found

    let activeHops () : string list =
        match mode with
        | Direct -> upstream.ActiveHops ()
        | Offline -> [ "Offline (Kill Switch)" ]
        | Proxy (label, _) -> label :: upstream.ActiveHops ()
        | WireGuard (tid, label, _) ->
            match findTunnel tid with
            | Some t when t.State = Vpn.TunnelState.Up && not t.Killed ->
                label :: upstream.ActiveHops ()
            | _ ->
                [ label + " [FAILED: FAIL-CLOSED]" ]

    let sendPacket (pkt: NetPacket) : Net.TxStatus =
        if not (gate.IsLive()) then
            blockedFailClosed <- blockedFailClosed + 1
            Net.TxStatus.Dropped
        else
            match mode with
            | Offline ->
                blockedFailClosed <- blockedFailClosed + 1
                Net.TxStatus.LinkDown
            | Direct ->
                let st = upstream.SendPacket pkt
                if st = Net.TxStatus.Sent then forwarded <- forwarded + 1
                st
            | Proxy (label, _host) ->
                let wrapped =
                    { pkt with
                        EncapHops = label :: pkt.EncapHops
                        Proto = "SOCKS5" }
                let st = upstream.SendPacket wrapped
                if st = Net.TxStatus.Sent then forwarded <- forwarded + 1
                st
            | WireGuard (tid, label, _endpoint) ->
                match findTunnel tid with
                | Some t when t.State = Vpn.TunnelState.Up && not t.Killed ->
                    let wrapped =
                        { pkt with
                            EncapHops = label :: pkt.EncapHops
                            Encrypted = true
                            Proto = "WG/UDP:51820" }
                    let st = upstream.SendPacket wrapped
                    if st = Net.TxStatus.Sent then
                        forwarded <- forwarded + 1
                        t.TxBytes <- t.TxBytes + int64 (max 64 pkt.Payload.Length)
                        t.RxBytes <- t.RxBytes + 96L
                    else
                        blockedFailClosed <- blockedFailClosed + 1
                    st
                | _ ->
                    // FAIL-CLOSED: tunnel is down or crashed — drop strictly, NEVER leak plaintext!
                    blockedFailClosed <- blockedFailClosed + 1
                    Net.TxStatus.Dropped

    let isOnline () =
        match mode with
        | Offline -> false
        | Direct -> upstream.IsOnline ()
        | Proxy _ -> upstream.IsOnline ()
        | WireGuard (tid, _, _) ->
            match findTunnel tid with
            | Some t -> t.State = Vpn.TunnelState.Up && not t.Killed && upstream.IsOnline ()
            | None -> false

    let netData =
        { new Net.INetData with
            member _.SubmitRx(_cap, _frame) = ()
            member _.SubmitTx(_off, _len, _csum, _frame) =
                let pkt =
                    { Id = forwarded + blockedFailClosed + 1
                      Origin = "INetData"
                      Dst = "0.0.0.0"
                      Proto = "RAW"
                      Payload = "frame"
                      EncapHops = []
                      Encrypted = false }
                sendPacket pkt |> ignore }

    let downstreamPort : NetDataPort =
        { SendPacket = sendPacket
          ActiveHops = activeHops
          IsOnline = isOnline
          NetDataCap = netData }

    let setMode (nextMode: NetRouteMode) : bool =
        if not (gate.IsLive()) then false
        else
            match nextMode with
            | WireGuard (tid, _, _) ->
                match findTunnel tid with
                | Some t when not t.Killed ->
                    for other in tunnels do
                        if other.TunnelId <> tid && other.State = Vpn.TunnelState.Up then
                            other.State <- Vpn.TunnelState.Down
                    t.State <- Vpn.TunnelState.Up
                    t.HandshakeAgeSec <- 4
                    mode <- WireGuard (t.TunnelId, t.Label, t.Endpoint)
                    true
                | _ -> false
            | Direct ->
                for t in tunnels do
                    if t.State = Vpn.TunnelState.Up then t.State <- Vpn.TunnelState.Down
                mode <- Direct
                true
            | Proxy (lbl, host) ->
                for t in tunnels do
                    if t.State = Vpn.TunnelState.Up then t.State <- Vpn.TunnelState.Down
                mode <- Proxy (lbl, host)
                true
            | Offline ->
                for t in tunnels do
                    if t.State = Vpn.TunnelState.Up then t.State <- Vpn.TunnelState.Down
                mode <- Offline
                true

    let killTunnel (tid: int) =
        match findTunnel tid with
        | Some t ->
            t.Killed <- true
            t.State <- Vpn.TunnelState.Failed
        | None -> ()

    let sendVpn (req: Vpn.ControlRequest) : Vpn.ControlResponse list =
        if not (gate.IsLive()) then [ Vpn.ControlResponse.Ack Vpn.VpnError.Denied ]
        else
            match req with
            | Vpn.ControlRequest.ListTunnels ->
                let total = tunnels.Count
                [ for i = 0 to total - 1 do
                    let t = tunnels.[i]
                    let status : Vpn.TunnelStatus =
                        { TunnelId = t.TunnelId
                          Kind = t.Kind
                          State = t.State
                          HandshakeAgeSec = t.HandshakeAgeSec
                          RxBytes = t.RxBytes
                          TxBytes = t.TxBytes }
                    yield Vpn.ControlResponse.Status (i, total, status, store.Alloc t.Label) ]
            | Vpn.ControlRequest.SetEnabled (tid, enabled) ->
                match findTunnel tid with
                | None -> [ Vpn.ControlResponse.Ack Vpn.VpnError.NotFound ]
                | Some t ->
                    if enabled then
                        if t.Killed then
                            t.Killed <- false
                        t.State <- Vpn.TunnelState.Up
                        t.HandshakeAgeSec <- 2
                        mode <- WireGuard (t.TunnelId, t.Label, t.Endpoint)
                        [ Vpn.ControlResponse.StateChanged (tid, Vpn.TunnelState.Up, t.HandshakeAgeSec)
                          Vpn.ControlResponse.Ack Vpn.VpnError.Ok ]
                    else
                        t.State <- Vpn.TunnelState.Down
                        match mode with
                        | WireGuard (activeId, _, _) when activeId = tid -> mode <- Direct
                        | _ -> ()
                        [ Vpn.ControlResponse.StateChanged (tid, Vpn.TunnelState.Down, 0)
                          Vpn.ControlResponse.Ack Vpn.VpnError.Ok ]
            | Vpn.ControlRequest.AddPeer (tid, _len, _cfg) ->
                match findTunnel tid with
                | Some _ -> [ Vpn.ControlResponse.Ack Vpn.VpnError.Ok ]
                | None -> [ Vpn.ControlResponse.Ack Vpn.VpnError.NotFound ]
            | Vpn.ControlRequest.RemovePeer (tid, _pid) ->
                match findTunnel tid with
                | Some _ -> [ Vpn.ControlResponse.Ack Vpn.VpnError.Ok ]
                | None -> [ Vpn.ControlResponse.Ack Vpn.VpnError.NotFound ]

    let vpnCap : VpnControlCap =
        { Send = sendVpn
          ReadLabel = store.Read
          GetRouteMode = fun () -> mode
          SetRouteMode = setMode
          GetHopChain = activeHops
          KillTunnel = killTunnel
          Stats = fun () -> { Forwarded = forwarded; BlockedFailClosed = blockedFailClosed; LeakedPlaintext = leakedPlaintext }
          IsLive = gate.IsLive
          Revoke = gate.Revoke
          OnRevoke = gate.OnRevoke }

    member _.VpnCap = vpnCap
    member _.DownstreamPort = downstreamPort
    member _.SetMode(m: NetRouteMode) = setMode m
    member _.KillTunnel(tid: int) = killTunnel tid
    member _.Stats() = { Forwarded = forwarded; BlockedFailClosed = blockedFailClosed; LeakedPlaintext = leakedPlaintext }

// ============================================================================
// 4. ThemeScopeInterposer (Theme.protocol.fs)
// ============================================================================

/// Creates an independent theme scope speaking Theme.ReadRequest / ControlRequest.
let createThemeScope (initial: Theme.ThemeSpec) : ThemeControlCap =
    let gate = CapGate()
    let mutable current = initial
    let listeners = ResizeArray<Theme.ThemeSpec -> unit>()

    let read (req: Theme.ReadRequest) : Theme.ReadResponse =
        match req with
        | Theme.ReadRequest.Get -> Theme.ReadResponse.Current current

    let write (req: Theme.ControlRequest) : Theme.ControlResponse =
        if not (gate.IsLive()) then Theme.ControlResponse.Ack Theme.ThemeError.Denied
        else
            match req with
            | Theme.ControlRequest.Set spec ->
                if spec.ScalePermille < 500us || spec.ScalePermille > 3000us then
                    Theme.ControlResponse.Ack Theme.ThemeError.OutOfRange
                else
                    current <- spec
                    for fn in listeners.ToArray() do fn current
                    Theme.ControlResponse.Ack Theme.ThemeError.Ok

    { Read = read
      Write = write
      OnChange = fun fn -> listeners.Add fn
      IsLive = gate.IsLive
      Revoke = gate.Revoke
      OnRevoke = gate.OnRevoke }

/// Compositional child ThemeScopeInterposer: seeds from ANY parent ThemeControlCap
/// at creation, then allows the child Environment to switch Dark/Light/HighContrast
/// independently without ever mutating the parent!
let deriveChildThemeScope (parent: ThemeControlCap) : ThemeControlCap =
    let seed =
        match parent.Read Theme.ReadRequest.Get with
        | Theme.ReadResponse.Current spec
        | Theme.ReadResponse.Changed spec -> spec
    createThemeScope seed

// ============================================================================
// 5. MemBudgetScopeInterposer (Memory.protocol.fs)
// ============================================================================

/// Compositional hierarchical memory budget speaking Memory.BudgetRequest/Response.
/// Supports strict monotonic subdivision (e.g. Root 4 GiB -> Child 512 MiB).
type MemBudgetScope(limitBytes: int64, maxChildren: int, parent: MemBudgetScope option) =
    let mutable usedBytes = 0L
    let mutable childCount = 0
    let mutable pressure = Memory.PressureLevel.Nominal
    let regions = Dictionary<int, int64>()
    let mutable nextHandle = 1

    member _.LimitBytes = limitBytes
    member _.UsedBytes = usedBytes
    member _.RemainingBytes = max 0L (limitBytes - usedBytes)
    member _.ChildBudgets = childCount

    member internal _.ReserveForChild(bytes: int64) : bool =
        if bytes <= 0L || childCount >= maxChildren || usedBytes + bytes > limitBytes then false
        else
            usedBytes <- usedBytes + bytes
            childCount <- childCount + 1
            true

    member this.Subdivide(childLimitBytes: int64, maxChildCount: int) : Result<MemBudgetScope, Memory.MemoryError> =
        if childLimitBytes <= 0L then Error Memory.MemoryError.OutOfBounds
        elif not (this.ReserveForChild childLimitBytes) then Error Memory.MemoryError.OutOfBudget
        else Ok (MemBudgetScope(childLimitBytes, maxChildCount, Some this))

    member this.Send(req: Memory.BudgetRequest) : Memory.BudgetResponse =
        match req with
        | Memory.BudgetRequest.InspectBudget ->
            Memory.BudgetResponse.Stats
                { LimitBytes = limitBytes
                  UsedBytes = usedBytes
                  ChildBudgets = childCount
                  Pressure = pressure }
        | Memory.BudgetRequest.AllocRegion (bytes, rights, _cache) ->
            if bytes <= 0L then Memory.BudgetResponse.Ack Memory.MemoryError.OutOfBounds
            elif usedBytes + bytes > limitBytes then Memory.BudgetResponse.Ack Memory.MemoryError.OutOfBudget
            else
                usedBytes <- usedBytes + bytes
                let h = nextHandle
                nextHandle <- nextHandle + 1
                regions.[h] <- bytes
                Memory.BudgetResponse.Allocated (bytes, rights, Wire.wrapBuffer h)
        | Memory.BudgetRequest.ReturnRegion buf ->
            let h = Wire.handle buf
            match regions.TryGetValue h with
            | true, bytes ->
                regions.Remove h |> ignore
                usedBytes <- max 0L (usedBytes - bytes)
                Memory.BudgetResponse.Ack Memory.MemoryError.Ok
            | _ -> Memory.BudgetResponse.Ack Memory.MemoryError.Revoked
        | Memory.BudgetRequest.AttenuateBudget (childLimit, childMax) ->
            match this.Subdivide(childLimit, childMax) with
            | Ok _ -> Memory.BudgetResponse.ChildBudget (childLimit, Wire.wrapChannel<Memory.IMemBudget> 1L 2L)
            | Error err -> Memory.BudgetResponse.Ack err
        | Memory.BudgetRequest.PressureHint (lvl, _reclaim) ->
            pressure <- lvl
            match parent with Some _ -> () | None -> ()
            Memory.BudgetResponse.Ack Memory.MemoryError.Ok

let createRootMemBudget (limitBytes: int64) (maxChildren: int) =
    MemBudgetScope(limitBytes, maxChildren, None)

// ============================================================================
// 6. Standard Protocol-Speaking Control-Plane Providers (zero globals)
// ============================================================================

let createDisplayControl (outputs: (Display.OutputInfo * Display.Mode list) list) : DisplayControlCap =
    let gate = CapGate()
    let table = Dictionary<int, Display.OutputInfo * Display.Mode list * int>()
    let order = ResizeArray<int>()
    for (info, modes) in outputs do
        table.[info.OutputId] <- (info, modes, 0)
        order.Add info.OutputId

    let send (req: Display.ControlRequest) : Display.ControlResponse list =
        if not (gate.IsLive()) then [ Display.ControlResponse.Ack Display.DisplayError.Denied ]
        else
            match req with
            | Display.ControlRequest.QueryOutputs ->
                let total = order.Count
                [ for i = 0 to total - 1 do
                    let (info, _, _) = table.[order.[i]]
                    yield Display.ControlResponse.Output (i, total, info) ]
            | Display.ControlRequest.QueryMode (oid, modeIdx) ->
                match table.TryGetValue oid with
                | true, (_, modes, _) when modeIdx >= 0 && modeIdx < modes.Length ->
                    [ Display.ControlResponse.ModeInfo (oid, modeIdx, modes.Length, modes.[modeIdx]) ]
                | _ -> [ Display.ControlResponse.Ack Display.DisplayError.InvalidMode ]
            | Display.ControlRequest.SetMode (oid, mode) ->
                match table.TryGetValue oid with
                | true, (info, modes, _) ->
                    let updated =
                        { info with
                            PreferredWidth = mode.Width
                            PreferredHeight = mode.Height
                            PreferredRefreshMHz = mode.RefreshMHz }
                    table.[oid] <- (updated, modes, 0)
                    [ Display.ControlResponse.Ack Display.DisplayError.Ok ]
                | _ -> [ Display.ControlResponse.Ack Display.DisplayError.InvalidMode ]
            | Display.ControlRequest.LeaseScanout oid ->
                if table.ContainsKey oid then
                    [ Display.ControlResponse.ScanoutLeased (oid, Wire.wrapChannel<Display.IDisplayScanout> 10L 11L) ]
                else [ Display.ControlResponse.Ack Display.DisplayError.InvalidMode ]

    { Send = send
      IsLive = gate.IsLive
      Revoke = gate.Revoke
      OnRevoke = gate.OnRevoke }

let createWifiControl (initialRadio: Net.RadioState) (networks: (Net.BssSummary * string) list) : WifiControlCap =
    let gate = CapGate()
    let store = BufStore()
    let mutable radio = initialRadio
    let items = ResizeArray<Net.BssSummary * string>()
    for pair in networks do items.Add pair

    let send (req: Net.WifiRequest) : Net.WifiResponse list =
        if not (gate.IsLive()) then [ Net.WifiResponse.Ack Net.NetError.Denied ]
        else
            match req with
            | Net.WifiRequest.SetRadioPower st ->
                radio <- st
                [ Net.WifiResponse.RadioChanged st; Net.WifiResponse.Ack Net.NetError.Ok ]
            | Net.WifiRequest.Scan ->
                if radio = Net.RadioState.Off then [ Net.WifiResponse.RadioChanged Net.RadioState.Off ]
                else
                    let total = items.Count
                    [ for i = 0 to total - 1 do
                        let (bss, ssid) = items.[i]
                        yield Net.WifiResponse.ScanResult (i, total, bss, store.Alloc ssid) ]
            | Net.WifiRequest.Connect (_sec, _len, _cred) ->
                if radio = Net.RadioState.Off then [ Net.WifiResponse.Ack Net.NetError.Denied ]
                else [ Net.WifiResponse.StateChanged (Net.WifiState.Connected, 36us, -52s); Net.WifiResponse.Ack Net.NetError.Ok ]
            | Net.WifiRequest.Disconnect ->
                for i = 0 to items.Count - 1 do
                    let (bss, ssid) = items.[i]
                    items.[i] <- ({ bss with Connected = false }, ssid)
                [ Net.WifiResponse.StateChanged (Net.WifiState.Disconnected, 0us, 0s); Net.WifiResponse.Ack Net.NetError.Ok ]
            | Net.WifiRequest.Forget (_len, _ssid) ->
                [ Net.WifiResponse.Ack Net.NetError.Ok ]

    { Send = send
      ReadLabel = store.Read
      IsLive = gate.IsLive
      Revoke = gate.Revoke
      OnRevoke = gate.OnRevoke }

let createBtControl (initialRadio: Bluetooth.RadioState) (devices: (Bluetooth.DeviceSummary * string) list) : BtControlCap =
    let gate = CapGate()
    let store = BufStore()
    let mutable radio = initialRadio
    let items = ResizeArray<Bluetooth.DeviceSummary * string>()
    for d in devices do items.Add d

    let send (req: Bluetooth.ControlRequest) : Bluetooth.ControlResponse list =
        if not (gate.IsLive()) then [ Bluetooth.ControlResponse.Ack Bluetooth.BtError.Denied ]
        else
            match req with
            | Bluetooth.ControlRequest.SetRadioPower st ->
                radio <- st
                [ Bluetooth.ControlResponse.RadioChanged st; Bluetooth.ControlResponse.Ack Bluetooth.BtError.Ok ]
            | Bluetooth.ControlRequest.ListDevices
            | Bluetooth.ControlRequest.StartScan ->
                if radio = Bluetooth.RadioState.Off then [ Bluetooth.ControlResponse.RadioChanged Bluetooth.RadioState.Off ]
                else
                    [ for i = 0 to items.Count - 1 do
                        let (dev, name) = items.[i]
                        yield Bluetooth.ControlResponse.DeviceFound (dev, store.Alloc name) ]
            | Bluetooth.ControlRequest.StopScan -> [ Bluetooth.ControlResponse.Ack Bluetooth.BtError.Ok ]
            | Bluetooth.ControlRequest.Connect peer ->
                for i = 0 to items.Count - 1 do
                    let (dev, name) = items.[i]
                    if dev.Peer = peer then items.[i] <- ({ dev with Connected = true }, name)
                [ Bluetooth.ControlResponse.ConnectionChanged (peer, Bluetooth.ConnectionState.Connected)
                  Bluetooth.ControlResponse.Ack Bluetooth.BtError.Ok ]
            | Bluetooth.ControlRequest.Disconnect peer ->
                for i = 0 to items.Count - 1 do
                    let (dev, name) = items.[i]
                    if dev.Peer = peer then items.[i] <- ({ dev with Connected = false }, name)
                [ Bluetooth.ControlResponse.ConnectionChanged (peer, Bluetooth.ConnectionState.Disconnected)
                  Bluetooth.ControlResponse.Ack Bluetooth.BtError.Ok ]
            | Bluetooth.ControlRequest.RequestPair (peer, _) ->
                for i = 0 to items.Count - 1 do
                    let (dev, name) = items.[i]
                    if dev.Peer = peer then items.[i] <- ({ dev with Paired = true }, name)
                [ Bluetooth.ControlResponse.Ack Bluetooth.BtError.Ok ]
            | Bluetooth.ControlRequest.Forget peer ->
                let mutable idx = -1
                for i = 0 to items.Count - 1 do
                    if (fst items.[i]).Peer = peer then idx <- i
                if idx >= 0 then items.RemoveAt idx
                [ Bluetooth.ControlResponse.Ack Bluetooth.BtError.Ok ]
            | Bluetooth.ControlRequest.OpenGatt _ ->
                [ Bluetooth.ControlResponse.GattOpened (Wire.wrapChannel<Bluetooth.IBtGattDevice> 20L 21L) ]

    { Send = send
      ReadLabel = store.Read
      IsLive = gate.IsLive
      Revoke = gate.Revoke
      OnRevoke = gate.OnRevoke }

let createBattery (telemetry: Battery.Telemetry) : BatteryCap =
    let gate = CapGate()
    let mutable current = telemetry
    let send (req: Battery.Request) : Battery.Response =
        match req with
        | Battery.Request.Query _ ->
            if gate.IsLive() then Battery.Response.State current
            else Battery.Response.State { current with State = Battery.ChargeState.NotPresent; Percent = 0uy }
    { Send = send
      IsLive = gate.IsLive
      Revoke = gate.Revoke
      OnRevoke = gate.OnRevoke }

let createPowerPolicy (initial: PowerPolicy.PowerProfile) : PowerPolicyCap =
    let gate = CapGate()
    let mutable profile = initial
    let send (req: PowerPolicy.Request) : PowerPolicy.Response =
        if not (gate.IsLive()) then PowerPolicy.Response.Ack PowerPolicy.PolicyError.Denied
        else
            match req with
            | PowerPolicy.Request.GetProfile -> PowerPolicy.Response.Profile profile
            | PowerPolicy.Request.SetProfile p ->
                profile <- p
                PowerPolicy.Response.Ack PowerPolicy.PolicyError.Ok
            | PowerPolicy.Request.RequestSleep _ ->
                PowerPolicy.Response.Ack PowerPolicy.PolicyError.Ok
    { Send = send
      IsLive = gate.IsLive
      Revoke = gate.Revoke
      OnRevoke = gate.OnRevoke }

let createInputPrefs (initial: InputPrefs.Settings) : InputPrefsCap =
    let gate = CapGate()
    let mutable current = initial
    let send (req: InputPrefs.Request) : InputPrefs.Response =
        if not (gate.IsLive()) then InputPrefs.Response.Ack InputPrefs.PrefsError.Denied
        else
            match req with
            | InputPrefs.Request.Get -> InputPrefs.Response.Current current
            | InputPrefs.Request.SetLayout l ->
                current <- { current with Layout = l }
                InputPrefs.Response.Ack InputPrefs.PrefsError.Ok
            | InputPrefs.Request.SetKeyRepeat (delay, rate) ->
                current <- { current with RepeatDelayMs = delay; RepeatRateCps = rate }
                InputPrefs.Response.Ack InputPrefs.PrefsError.Ok
            | InputPrefs.Request.SetPointer (spd, nat, tap, lh) ->
                current <-
                    { current with
                        PointerSpeedPermille = spd
                        NaturalScroll = nat
                        TapToClick = tap
                        LeftHanded = lh }
                InputPrefs.Response.Ack InputPrefs.PrefsError.Ok
    { Send = send
      IsLive = gate.IsLive
      Revoke = gate.Revoke
      OnRevoke = gate.OnRevoke }

/// Strict Secret masking sentinel used by ClipboardChooser provider & UI.
[<Literal>]
let SecretMask = "\u2022\u2022\u2022\u2022\u2022\u2022"

/// Trusted ClipboardChooser provider. Strictly masks `preview` whenever
/// `meta.Sensitivity = Clipboard.Sensitivity.Secret` — raw secret bytes never
/// leave the provider on `ListHistory`.
let createClipboardChooser (initial: (Clipboard.HistoryMeta * string) list) : ClipboardChooserCap =
    let gate = CapGate()
    let store = BufStore()
    let entries = ResizeArray<Clipboard.HistoryMeta * string>()
    for item in initial do entries.Add item

    let send (req: Clipboard.ChooserRequest) : Clipboard.ChooserResponse list =
        if not (gate.IsLive()) then [ Clipboard.ChooserResponse.Ack Clipboard.ClipboardError.Denied ]
        else
            match req with
            | Clipboard.ChooserRequest.ListHistory ->
                let total = entries.Count
                [ for i = 0 to total - 1 do
                    let (meta, rawText) = entries.[i]
                    let safePreview =
                        match meta.Sensitivity with
                        | Clipboard.Sensitivity.Secret -> SecretMask
                        | Clipboard.Sensitivity.Normal -> rawText
                    yield Clipboard.ChooserResponse.HistoryEntry (i, total, meta, store.Alloc safePreview) ]
            | Clipboard.ChooserRequest.Pin (eid, pinned) ->
                for i = 0 to entries.Count - 1 do
                    let (m, txt) = entries.[i]
                    if m.EntryId = eid then entries.[i] <- ({ m with Pinned = pinned }, txt)
                [ Clipboard.ChooserResponse.Ack Clipboard.ClipboardError.Ok ]
            | Clipboard.ChooserRequest.Delete eid ->
                let mutable idx = -1
                for i = 0 to entries.Count - 1 do
                    if (fst entries.[i]).EntryId = eid then idx <- i
                if idx >= 0 then entries.RemoveAt idx
                [ Clipboard.ChooserResponse.Ack Clipboard.ClipboardError.Ok ]
            | Clipboard.ChooserRequest.ClearAll ->
                entries.Clear()
                [ Clipboard.ChooserResponse.Ack Clipboard.ClipboardError.Ok ]
            | Clipboard.ChooserRequest.ApprovePaste _
            | Clipboard.ChooserRequest.CancelPaste _ ->
                [ Clipboard.ChooserResponse.Ack Clipboard.ClipboardError.Ok ]

    { Send = send
      ReadPreview = store.Read
      IsLive = gate.IsLive
      Revoke = gate.Revoke
      OnRevoke = gate.OnRevoke }

let createNotifyControl (initialDnd: bool) (initialEntries: (int64 * Notify.Urgency * string) list) : NotifyControlCap =
    let gate = CapGate()
    let store = BufStore()
    let mutable dnd = initialDnd
    let entries = ResizeArray<int64 * Notify.Urgency * string>()
    for e in initialEntries do entries.Add e

    let send (req: Notify.ControlRequest) : Notify.ControlResponse list =
        if not (gate.IsLive()) then [ Notify.ControlResponse.Ack Notify.NotifyError.Denied ]
        else
            match req with
            | Notify.ControlRequest.SetDoNotDisturb v ->
                dnd <- v
                [ Notify.ControlResponse.DndChanged v; Notify.ControlResponse.Ack Notify.NotifyError.Ok ]
            | Notify.ControlRequest.ListActive ->
                let total = entries.Count
                let head = Notify.ControlResponse.DndChanged dnd
                let list =
                    [ for i = 0 to total - 1 do
                        let (nid, urg, body) = entries.[i]
                        yield Notify.ControlResponse.Entry (i, total, nid, urg, body.Length, store.Alloc body) ]
                head :: list
            | Notify.ControlRequest.Dismiss nid ->
                let mutable idx = -1
                for i = 0 to entries.Count - 1 do
                    let (id, _, _) = entries.[i]
                    if id = nid then idx <- i
                if idx >= 0 then entries.RemoveAt idx
                [ Notify.ControlResponse.Ack Notify.NotifyError.Ok ]
            | Notify.ControlRequest.ClearAll ->
                entries.Clear()
                [ Notify.ControlResponse.Ack Notify.NotifyError.Ok ]

    { Send = send
      ReadBody = store.Read
      IsLive = gate.IsLive
      Revoke = gate.Revoke
      OnRevoke = gate.OnRevoke }

/// Privacy & Capabilities audit provider. Each entry may carry a real
/// `onRevoke` callback wired to the underlying capability gate so clicking
/// Revoke in Settings immediately severs the delegated grant live.
let createGrantAudit (initial: (GrantAudit.GrantEntry * string * (unit -> unit)) list) : GrantAuditCap =
    let gate = CapGate()
    let store = BufStore()
    let entries = ResizeArray<GrantAudit.GrantEntry * string * (unit -> unit)>()
    for item in initial do entries.Add item

    let send (req: GrantAudit.Request) : GrantAudit.Response list =
        if not (gate.IsLive()) then [ GrantAudit.Response.Ack GrantAudit.AuditError.Denied ]
        else
            match req with
            | GrantAudit.Request.ListGrants ->
                let total = entries.Count
                [ for i = 0 to total - 1 do
                    let (entry, label, _) = entries.[i]
                    yield GrantAudit.Response.Entry (i, total, entry, store.Alloc label) ]
            | GrantAudit.Request.Revoke gid ->
                let mutable found = -1
                for i = 0 to entries.Count - 1 do
                    let (e, _, _) = entries.[i]
                    if e.GrantId = gid then found <- i
                if found < 0 then [ GrantAudit.Response.Ack GrantAudit.AuditError.NotFound ]
                else
                    let (entry, label, revokeFn) = entries.[found]
                    if not entry.Revocable then
                        [ GrantAudit.Response.Ack GrantAudit.AuditError.NotRevocable ]
                    else
                        entries.[found] <- ({ entry with Active = false }, label, revokeFn)
                        revokeFn ()
                        [ GrantAudit.Response.Revoked gid
                          GrantAudit.Response.Ack GrantAudit.AuditError.Ok ]

    { Send = send
      ReadLabel = store.Read
      IsLive = gate.IsLive
      Revoke = gate.Revoke
      OnRevoke = gate.OnRevoke }

let createCompartmentControl (initial: (Compartment.CompartmentInfo * string) list) : CompartmentControlCap =
    let gate = CapGate()
    let store = BufStore()
    let entries = ResizeArray<Compartment.CompartmentInfo * string>()
    for item in initial do entries.Add item

    let setState cid st =
        let mutable ok = false
        for i = 0 to entries.Count - 1 do
            let (info, lbl) = entries.[i]
            if info.Id = cid then
                entries.[i] <- ({ info with State = st }, lbl)
                ok <- true
        if ok then
            [ Compartment.ControlResponse.StateChanged (cid, st)
              Compartment.ControlResponse.Ack Compartment.CompartmentError.Ok ]
        else [ Compartment.ControlResponse.Ack Compartment.CompartmentError.NotFound ]

    let send (req: Compartment.ControlRequest) : Compartment.ControlResponse list =
        if not (gate.IsLive()) then [ Compartment.ControlResponse.Ack Compartment.CompartmentError.Denied ]
        else
            match req with
            | Compartment.ControlRequest.ListCompartments ->
                let total = entries.Count
                [ for i = 0 to total - 1 do
                    let (info, lbl) = entries.[i]
                    yield Compartment.ControlResponse.Entry (i, total, info, store.Alloc lbl) ]
            | Compartment.ControlRequest.Start cid -> setState cid Compartment.RunState.Running
            | Compartment.ControlRequest.Pause cid -> setState cid Compartment.RunState.Paused
            | Compartment.ControlRequest.Resume cid -> setState cid Compartment.RunState.Running
            | Compartment.ControlRequest.Stop cid -> setState cid Compartment.RunState.Stopped
            | Compartment.ControlRequest.SetBudget (cid, memMiB, shares) ->
                let mutable ok = false
                for i = 0 to entries.Count - 1 do
                    let (info, lbl) = entries.[i]
                    if info.Id = cid then
                        entries.[i] <- ({ info with MemLimitMiB = memMiB; CpuShares = shares }, lbl)
                        ok <- true
                [ Compartment.ControlResponse.Ack (if ok then Compartment.CompartmentError.Ok else Compartment.CompartmentError.NotFound) ]

    { Send = send
      ReadLabel = store.Read
      IsLive = gate.IsLive
      Revoke = gate.Revoke
      OnRevoke = gate.OnRevoke }

let createGenerationControl (initial: (GenerationControl.GenerationEntry * string) list) : GenerationControlCap =
    let gate = CapGate()
    let store = BufStore()
    let entries = ResizeArray<GenerationControl.GenerationEntry * string>()
    for item in initial do entries.Add item

    let send (req: GenerationControl.Request) : GenerationControl.Response list =
        if not (gate.IsLive()) then [ GenerationControl.Response.Ack GenerationControl.GenError.Denied ]
        else
            match req with
            | GenerationControl.Request.ListGenerations ->
                let total = entries.Count
                [ for i = 0 to total - 1 do
                    let (info, lbl) = entries.[i]
                    yield GenerationControl.Response.Entry (i, total, info, store.Alloc lbl) ]
            | GenerationControl.Request.CheckUpdate ->
                [ GenerationControl.Response.UpdateInfo (GenerationControl.UpdateStatus.Available, 43, 184320, 1000us) ]
            | GenerationControl.Request.StageUpdate gid ->
                for i = 0 to entries.Count - 1 do
                    let (info, lbl) = entries.[i]
                    if info.GenerationId = gid then
                        entries.[i] <- ({ info with State = GenerationControl.GenerationState.Staged }, lbl)
                [ GenerationControl.Response.Ack GenerationControl.GenError.Ok ]
            | GenerationControl.Request.ArmTrial gid ->
                for i = 0 to entries.Count - 1 do
                    let (info, lbl) = entries.[i]
                    if info.GenerationId = gid then
                        entries.[i] <- ({ info with State = GenerationControl.GenerationState.TrialPending }, lbl)
                [ GenerationControl.Response.Ack GenerationControl.GenError.Ok ]
            | GenerationControl.Request.Confirm ->
                [ GenerationControl.Response.Ack GenerationControl.GenError.Ok ]
            | GenerationControl.Request.Rollback ->
                [ GenerationControl.Response.Ack GenerationControl.GenError.Ok ]

    { Send = send
      ReadLabel = store.Read
      IsLive = gate.IsLive
      Revoke = gate.Revoke
      OnRevoke = gate.OnRevoke }

let createVolumeControl (initial: (Volume.VolumeInfo * string) list) : VolumeControlCap =
    let gate = CapGate()
    let store = BufStore()
    let entries = ResizeArray<Volume.VolumeInfo * string>()
    for item in initial do entries.Add item

    let send (req: Volume.ControlRequest) : Volume.ControlResponse list =
        if not (gate.IsLive()) then [ Volume.ControlResponse.Ack Volume.VolumeError.Denied ]
        else
            match req with
            | Volume.ControlRequest.ListVolumes ->
                let total = entries.Count
                [ for i = 0 to total - 1 do
                    let (info, lbl) = entries.[i]
                    yield Volume.ControlResponse.Entry (i, total, info, store.Alloc lbl) ]
            | Volume.ControlRequest.QuerySpace vid ->
                let mutable resp = [ Volume.ControlResponse.Ack Volume.VolumeError.NotFound ]
                for (info, _) in entries do
                    if info.VolumeId = vid then
                        resp <- [ Volume.ControlResponse.Space (vid, info.TotalMiB, info.FreeMiB) ]
                resp
            | Volume.ControlRequest.Mount (vid, ro) ->
                let st = if ro then Volume.MountState.ReadOnly else Volume.MountState.Mounted
                for i = 0 to entries.Count - 1 do
                    let (info, lbl) = entries.[i]
                    if info.VolumeId = vid then entries.[i] <- ({ info with State = st }, lbl)
                [ Volume.ControlResponse.StateChanged (vid, st); Volume.ControlResponse.Ack Volume.VolumeError.Ok ]
            | Volume.ControlRequest.Eject vid ->
                for i = 0 to entries.Count - 1 do
                    let (info, lbl) = entries.[i]
                    if info.VolumeId = vid then entries.[i] <- ({ info with State = Volume.MountState.Detached }, lbl)
                [ Volume.ControlResponse.StateChanged (vid, Volume.MountState.Detached); Volume.ControlResponse.Ack Volume.VolumeError.Ok ]

    { Send = send
      ReadLabel = store.Read
      IsLive = gate.IsLive
      Revoke = gate.Revoke
      OnRevoke = gate.OnRevoke }

let createDeviceWatch (devices: (int64 * DeviceWatch.BusKind * uint32 * uint16 * uint16 * string) list) : DeviceWatchCap =
    let gate = CapGate()
    let store = BufStore()
    let send (req: DeviceWatch.WatchRequest) : DeviceWatch.WatchEvent list =
        if not (gate.IsLive()) then []
        else
            match req with
            | DeviceWatch.WatchRequest.Enumerate ->
                [ for (devId, bus, cls, vid, pid, meta) in devices do
                    yield DeviceWatch.WatchEvent.Arrived (devId, bus, cls, vid, pid, meta.Length, store.Alloc meta)
                  yield DeviceWatch.WatchEvent.Enumerated devices.Length ]
    { Send = send
      ReadMeta = store.Read
      IsLive = gate.IsLive
      Revoke = gate.Revoke
      OnRevoke = gate.OnRevoke }

let createClockControl (initial: ClockControl.ClockState) (initialTz: string) : ClockControlCap =
    let gate = CapGate()
    let store = BufStore()
    let mutable state = initial
    let mutable tzName = initialTz
    let send (req: ClockControl.Request) : ClockControl.Response =
        if not (gate.IsLive()) then ClockControl.Response.Ack ClockControl.ClockError.Denied
        else
            match req with
            | ClockControl.Request.Query ->
                ClockControl.Response.State (state, tzName.Length, store.Alloc tzName)
            | ClockControl.Request.SetTimezone (offsetMin, _len, buf) ->
                let name = store.Read buf
                if name.Length > 0 then tzName <- name
                state <- { state with TzOffsetMin = offsetMin }
                ClockControl.Response.Ack ClockControl.ClockError.Ok
            | ClockControl.Request.SetNtp enabled ->
                state <- { state with NtpEnabled = enabled }
                ClockControl.Response.Ack ClockControl.ClockError.Ok
            | ClockControl.Request.SetWallClock unixSec ->
                state <- { state with WallUnixSec = unixSec }
                ClockControl.Response.Ack ClockControl.ClockError.Ok
    { Send = send
      ReadTzName = store.Read
      IsLive = gate.IsLive
      Revoke = gate.Revoke
      OnRevoke = gate.OnRevoke }
