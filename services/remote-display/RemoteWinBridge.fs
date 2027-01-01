module RemoteWinBridge

// ============================================================================
// Pure-F# RBT-OS Remote Windows Bridge Service
// (services/remote-display/RemoteWinBridge.fs).
//
// Wires together:
//   1. Mutual-authenticated Noise_IK_25519_ChaChaPoly_BLAKE2s encrypted channel
//      (`RemoteDisplayWire`) — fail-closed against unknown keys, tampering,
//      and packet replay.
//   2. First-class Virtual Remote Outputs & Barrier topology (`VirtualDisplay`).
//   3. Wave M6 zero-copy `VideoCodec/1` encode (`VideoCodecSvc`) for per-window
//      rootless streams with dirty-rect / damage pacing and zero managed pixel
//      copies (`bsCopies = 0, pxCopies = 0`).
//   4. Explicit single-shot paste-only clipboard grant (ZERO ambient clipboard
//      broadcast to remote peers).
//   5. Deterministic instant `revokePeerSession` tearing down Noise keys,
//      remote window maps, and VideoCodec/1 sessions with 0 leaked buffers/leases.
//
// Architectural invariants (os/ARCHITECTURE.md):
//   - 100% pure F#, ZERO C, ZERO ambient globals, ZERO [<NoAlloc>].
//   - Zero manual free/bail paths; off-heap slabs managed by cleaner/session teardown.
//   - Compiles cleanly under both rbtc --kernel and dotnet fsi --define:HOST_TEST.
// ============================================================================

open CompositorCap
open VideoCodecWire
open VideoCodecSvc
open RemoteDisplayWire
open VirtualDisplay

// ============================================================================
// Explicit Off-Heap Stream Buffer Binding (Zero Managed Pixel Arrays!)
// ============================================================================

type StreamBufferBinding = {
    SurfaceBufHandle: BufH
    SurfaceKva: KPtr
    SurfacePaddr: PAddr
    SurfaceDma: DmaAddr
    SurfaceGpuVa: GttVa
    SurfaceCapBytes: int<bytes>
    BitstreamBufHandle: BufH
    BitstreamKva: KPtr
    BitstreamPaddr: PAddr
    BitstreamDma: DmaAddr
    BitstreamGpuVa: GttVa
    BitstreamCapBytes: int<bytes>
}

type PairedPeerConfig = {
    PeerId: PeerId
    StaticPublicKey: byte[]
    SlotHint: string option
    PreferredCodec: RemoteCodecKind
    MaxWidth: int
    MaxHeight: int
    MinFrameIntervalUs: uint64
}

type OneShotPasteTicket = {
    GrantId: uint64
    PeerId: PeerId
    TargetWindowId: WindowId
    Mime: string
    Payload: byte[]
    mutable Consumed: bool
}

type RemoteWindowStream = {
    WindowId: WindowId
    Generation: int64
    Codec: RemoteCodecKind
    Width: int
    Height: int
    CodecClient: VideoCodecClient
    Buffers: StreamBufferBinding
    mutable NextSeq: uint32
    mutable LastPtsUs: uint64
    mutable HasEncodedKeyframe: bool
    mutable FramesEncoded: int64
    mutable FramesSkippedUnchanged: int64
    mutable LastAckedSeq: uint32
}

type PeerSession = {
    Config: PairedPeerConfig
    Transport: NoiseTransport
    Streams: ResizeArray<RemoteWindowStream>
    mutable Connected: bool
    mutable Revoked: bool
    mutable PendingPaste: OneShotPasteTicket option
    mutable PacketsSent: int64
    mutable PacketsReceived: int64
    mutable BytesEncryptedSent: int64
}

type BridgeTelemetry = {
    mutable HandshakesAccepted: int64
    mutable HandshakesRejectedUntrusted: int64
    mutable HandshakesRejectedInvalid: int64
    mutable RejectedCryptoPackets: int64
    mutable RejectedReplayPackets: int64
    mutable BlockedUnauthorizedFrames: int64
    mutable SkippedUnchangedFrames: int64
    mutable EncodedWindowFrames: int64
    mutable PasteGrantsDelivered: int64
    mutable RejectedAmbientClipboard: int64
    mutable ActiveStreamTeardowns: int64
}

type RemoteBridgeService = {
    HostStaticKey: NoiseKeyPair
    Display: DisplayManager
    CodecBroker: VideoCodecBroker
    CodecAuthority: VideoCodecAuthority
    EncodeGrant: VideoCodecGrant
    BindWindowBuffers: WindowId -> int -> int -> Result<StreamBufferBinding, string>
    PairedPeers: ResizeArray<PairedPeerConfig>
    Sessions: ResizeArray<PeerSession>
    Telemetry: BridgeTelemetry
    mutable NextHandshakeSeq: int64
    mutable NextPasteGrantId: uint64
}

let private toVideoCodecId (c: RemoteCodecKind) : VideoCodecId =
    match c with
    | CodecH264 -> H264
    | CodecHevc -> Hevc
    | CodecVp9  -> Vp9
    | CodecAv1  -> Av1

let createBridgeService
    (hostStaticKey: NoiseKeyPair)
    (display: DisplayManager)
    (codecBroker: VideoCodecBroker)
    (codecAuthority: VideoCodecAuthority)
    (encodeGrant: VideoCodecGrant)
    (bindWindowBuffers: WindowId -> int -> int -> Result<StreamBufferBinding, string>)
    : RemoteBridgeService =
    {
        HostStaticKey = hostStaticKey
        Display = display
        CodecBroker = codecBroker
        CodecAuthority = codecAuthority
        EncodeGrant = encodeGrant
        BindWindowBuffers = bindWindowBuffers
        PairedPeers = ResizeArray<PairedPeerConfig>()
        Sessions = ResizeArray<PeerSession>()
        Telemetry = {
            HandshakesAccepted = 0L
            HandshakesRejectedUntrusted = 0L
            HandshakesRejectedInvalid = 0L
            RejectedCryptoPackets = 0L
            RejectedReplayPackets = 0L
            BlockedUnauthorizedFrames = 0L
            SkippedUnchangedFrames = 0L
            EncodedWindowFrames = 0L
            PasteGrantsDelivered = 0L
            RejectedAmbientClipboard = 0L
            ActiveStreamTeardowns = 0L
        }
        NextHandshakeSeq = 1L
        NextPasteGrantId = 1UL
    }

let registerPairedPeer (svc: RemoteBridgeService) (cfg: PairedPeerConfig) : unit =
    svc.PairedPeers.Add cfg

let private findPairedByPubKey (svc: RemoteBridgeService) (pubKey: byte[]) : PairedPeerConfig option =
    let mutable found = None
    let mutable i = 0
    while i < svc.PairedPeers.Count && found.IsNone do
        if ctEquals svc.PairedPeers.[i].StaticPublicKey pubKey then
            found <- Some svc.PairedPeers.[i]
        i <- i + 1
    found

let findPeerSession (svc: RemoteBridgeService) (peerId: PeerId) : PeerSession option =
    let mutable found = None
    let mutable i = 0
    while i < svc.Sessions.Count && found.IsNone do
        let s = svc.Sessions.[i]
        if peerIdEquals s.Config.PeerId peerId && not s.Revoked then
            found <- Some s
        i <- i + 1
    found

let private findWindowStream (sess: PeerSession) (wid: WindowId) : RemoteWindowStream option =
    let mutable found = None
    let mutable i = 0
    while i < sess.Streams.Count && found.IsNone do
        if windowIdEquals sess.Streams.[i].WindowId wid then
            found <- Some sess.Streams.[i]
        i <- i + 1
    found

// ============================================================================
// Mutual-Authenticated Noise_IK Handshake Acceptance (Fail-Closed)
// ============================================================================

/// Accept a Noise_IK initiation from a remote Windows companion.
/// Verifies the client's encrypted static X25519 public key strictly against
/// `svc.PairedPeers` BEFORE issuing a response or activating the virtual output!
let acceptNoiseInitiation (svc: RemoteBridgeService) (initMsg: byte[]) : Result<PeerId * byte[], string> =
    let mutable matchedPeer : PairedPeerConfig option = None
    let checkKey (remotePub: byte[]) : bool =
        match findPairedByPubKey svc remotePub with
        | Some cfg ->
            matchedPeer <- Some cfg
            true
        | None -> false
    let seq = svc.NextHandshakeSeq
    svc.NextHandshakeSeq <- seq + 1L
    match noiseRespondToInitiation svc.HostStaticKey ("srv-" + string seq) checkKey initMsg with
    | Result.Error e ->
        if e = "noise_untrusted_peer_key" then
            svc.Telemetry.HandshakesRejectedUntrusted <- svc.Telemetry.HandshakesRejectedUntrusted + 1L
        else
            svc.Telemetry.HandshakesRejectedInvalid <- svc.Telemetry.HandshakesRejectedInvalid + 1L
        Result.Error e
    | Result.Ok (respMsg, transport) ->
        match matchedPeer with
        | None ->
            noiseZeroizeTransport transport
            svc.Telemetry.HandshakesRejectedUntrusted <- svc.Telemetry.HandshakesRejectedUntrusted + 1L
            Result.Error "noise_untrusted_peer_key"
        | Some cfg ->
            // Replace any prior stale session for this peer cleanly
            let mutable idx = svc.Sessions.Count - 1
            while idx >= 0 do
                if peerIdEquals svc.Sessions.[idx].Config.PeerId cfg.PeerId then
                    noiseZeroizeTransport svc.Sessions.[idx].Transport
                    svc.Sessions.RemoveAt idx
                idx <- idx - 1
            let sess : PeerSession = {
                Config = cfg
                Transport = transport
                Streams = ResizeArray<RemoteWindowStream>()
                Connected = true
                Revoked = false
                PendingPaste = None
                PacketsSent = 0L
                PacketsReceived = 0L
                BytesEncryptedSent = 0L
            }
            svc.Sessions.Add sess
            svc.Telemetry.HandshakesAccepted <- svc.Telemetry.HandshakesAccepted + 1L
            activateVirtualOutput svc.Display cfg.PeerId |> ignore
            Result.Ok (cfg.PeerId, respMsg)

// ============================================================================
// Per-Window VideoCodec/1 Encode Stream Lifecycle (Zero Pixel/Bitstream Copies)
// ============================================================================

let private teardownWindowStream (svc: RemoteBridgeService) (sess: PeerSession) (wid: WindowId) : bool =
    let mutable idx = -1
    let mutable i = 0
    while i < sess.Streams.Count && idx < 0 do
        if windowIdEquals sess.Streams.[i].WindowId wid then idx <- i
        i <- i + 1
    if idx < 0 then false
    else
        let st = sess.Streams.[idx]
        revokeSession svc.CodecBroker svc.CodecAuthority st.CodecClient.SessionId |> ignore
        sess.Streams.RemoveAt idx
        svc.Telemetry.ActiveStreamTeardowns <- svc.Telemetry.ActiveStreamTeardowns + 1L
        true

let private ensureWindowStream
    (svc: RemoteBridgeService)
    (sess: PeerSession)
    (wid: WindowId)
    (gen: int64)
    (w: int)
    (h: int)
    : Result<RemoteWindowStream, string> =
    match findWindowStream sess wid with
    | Some existing when existing.Generation = gen && existing.Width = w && existing.Height = h ->
        Result.Ok existing
    | Some _ ->
        teardownWindowStream svc sess wid |> ignore
        match svc.BindWindowBuffers wid w h with
        | Result.Error e -> Result.Error e
        | Result.Ok bufs ->
            let vcodec = toVideoCodecId sess.Config.PreferredCodec
            match clientOpen svc.CodecBroker svc.EncodeGrant vcodec Encode Bgra8 w h 60 1 8000 1 kptrNull 0 with
            | CodecErr _ -> Result.Error "videocodec_open_failed"
            | CodecOk client ->
                match registerOffHeapBuffer svc.CodecBroker client.SessionId bufs.SurfaceBufHandle bufs.SurfaceKva bufs.SurfacePaddr bufs.SurfaceDma bufs.SurfaceGpuVa bufs.SurfaceCapBytes with
                | CodecErr _ ->
                    revokeSession svc.CodecBroker svc.CodecAuthority client.SessionId |> ignore
                    Result.Error "videocodec_reg_surface_failed"
                | CodecOk _ ->
                    match registerOffHeapBuffer svc.CodecBroker client.SessionId bufs.BitstreamBufHandle bufs.BitstreamKva bufs.BitstreamPaddr bufs.BitstreamDma bufs.BitstreamGpuVa bufs.BitstreamCapBytes with
                    | CodecErr _ ->
                        revokeSession svc.CodecBroker svc.CodecAuthority client.SessionId |> ignore
                        Result.Error "videocodec_reg_bitstream_failed"
                    | CodecOk _ ->
                        let st : RemoteWindowStream = {
                            WindowId = wid
                            Generation = gen
                            Codec = sess.Config.PreferredCodec
                            Width = w
                            Height = h
                            CodecClient = client
                            Buffers = bufs
                            NextSeq = 1u
                            LastPtsUs = 0UL
                            HasEncodedKeyframe = false
                            FramesEncoded = 0L
                            FramesSkippedUnchanged = 0L
                            LastAckedSeq = 0u
                        }
                        sess.Streams.Add st
                        Result.Ok st
    | None ->
        match svc.BindWindowBuffers wid w h with
        | Result.Error e -> Result.Error e
        | Result.Ok bufs ->
            let vcodec = toVideoCodecId sess.Config.PreferredCodec
            match clientOpen svc.CodecBroker svc.EncodeGrant vcodec Encode Bgra8 w h 60 1 8000 1 kptrNull 0 with
            | CodecErr _ -> Result.Error "videocodec_open_failed"
            | CodecOk client ->
                match registerOffHeapBuffer svc.CodecBroker client.SessionId bufs.SurfaceBufHandle bufs.SurfaceKva bufs.SurfacePaddr bufs.SurfaceDma bufs.SurfaceGpuVa bufs.SurfaceCapBytes with
                | CodecErr _ ->
                    revokeSession svc.CodecBroker svc.CodecAuthority client.SessionId |> ignore
                    Result.Error "videocodec_reg_surface_failed"
                | CodecOk _ ->
                    match registerOffHeapBuffer svc.CodecBroker client.SessionId bufs.BitstreamBufHandle bufs.BitstreamKva bufs.BitstreamPaddr bufs.BitstreamDma bufs.BitstreamGpuVa bufs.BitstreamCapBytes with
                    | CodecErr _ ->
                        revokeSession svc.CodecBroker svc.CodecAuthority client.SessionId |> ignore
                        Result.Error "videocodec_reg_bitstream_failed"
                    | CodecOk _ ->
                        let st : RemoteWindowStream = {
                            WindowId = wid
                            Generation = gen
                            Codec = sess.Config.PreferredCodec
                            Width = w
                            Height = h
                            CodecClient = client
                            Buffers = bufs
                            NextSeq = 1u
                            LastPtsUs = 0UL
                            HasEncodedKeyframe = false
                            FramesEncoded = 0L
                            FramesSkippedUnchanged = 0L
                            LastAckedSeq = 0u
                        }
                        sess.Streams.Add st
                        Result.Ok st

let private sealForSession (sess: PeerSession) (msg: HostToPeerMsg) : Result<byte[], string> =
    match sealHostMsg sess.Transport msg with
    | Result.Error e -> Result.Error e
    | Result.Ok env ->
        sess.PacketsSent <- sess.PacketsSent + 1L
        sess.BytesEncryptedSent <- sess.BytesEncryptedSent + int64 env.Length
        Result.Ok env

/// Flush all pending `CompositorBridgeAction`s from `VirtualDisplay` into
/// encrypted Noise wire packets targeted at their respective authenticated peers!
let flushCompositorActions (svc: RemoteBridgeService) : (PeerId * byte[]) list =
    let actions = drainBridgeActions svc.Display
    let out = ResizeArray<PeerId * byte[]>()
    for act in actions do
        match act with
        | ActionMapRemoteWindow (peerId, wid, gen, title, appId, geom) ->
            // Defense-in-depth: double check window is strictly authorized for peerId!
            if isWindowMappedOnPeer svc.Display wid peerId then
                match findPeerSession svc peerId with
                | Some sess ->
                    match ensureWindowStream svc sess wid gen geom.W geom.H with
                    | Result.Ok _ ->
                        let msg = WindowMap (windowIdValue wid, title, appId, geom.X, geom.Y, geom.W, geom.H, sess.Config.PreferredCodec, gen)
                        match sealForSession sess msg with
                        | Result.Ok pkt -> out.Add (peerId, pkt)
                        | Result.Error _ -> ()
                    | Result.Error _ -> ()
                | None -> ()
        | ActionUnmapRemoteWindow (peerId, wid, gen, reason) ->
            match findPeerSession svc peerId with
            | Some sess ->
                teardownWindowStream svc sess wid |> ignore
                match sealForSession sess (WindowUnmap (windowIdValue wid, gen, reason)) with
                | Result.Ok pkt -> out.Add (peerId, pkt)
                | Result.Error _ -> ()
            | None -> ()
        | ActionUpdateRemoteGeometry (peerId, wid, geom) ->
            if isWindowMappedOnPeer svc.Display wid peerId then
                match findPeerSession svc peerId with
                | Some sess ->
                    match sealForSession sess (WindowGeometry (windowIdValue wid, geom.X, geom.Y, geom.W, geom.H)) with
                    | Result.Ok pkt -> out.Add (peerId, pkt)
                    | Result.Error _ -> ()
                | None -> ()
        | ActionBarrierEnter (peerId, lx, ly, mods, serial) ->
            match findPeerSession svc peerId with
            | Some sess ->
                match sealForSession sess (BarrierEnter (lx, ly, mods, serial)) with
                | Result.Ok pkt -> out.Add (peerId, pkt)
                | Result.Error _ -> ()
            | None -> ()
        | ActionBarrierLeave (peerId, serial) ->
            match findPeerSession svc peerId with
            | Some sess ->
                match sealForSession sess (BarrierLeave serial) with
                | Result.Ok pkt -> out.Add (peerId, pkt)
                | Result.Error _ -> ()
            | None -> ()
        | ActionBarrierPointer (peerId, lx, ly, btns, timeMs) ->
            match findPeerSession svc peerId with
            | Some sess ->
                match sealForSession sess (BarrierPointer (lx, ly, btns, timeMs)) with
                | Result.Ok pkt -> out.Add (peerId, pkt)
                | Result.Error _ -> ()
            | None -> ()
        | ActionBarrierKey (peerId, kc, pressed, mods, timeMs) ->
            match findPeerSession svc peerId with
            | Some sess ->
                match sealForSession sess (BarrierKey (kc, pressed, mods, timeMs)) with
                | Result.Ok pkt -> out.Add (peerId, pkt)
                | Result.Error _ -> ()
            | None -> ()
        | ActionPeerRevoked _ -> ()
    let mutable res = []
    let mutable i = out.Count - 1
    while i >= 0 do
        res <- out.[i] :: res
        i <- i - 1
    res

/// Zero-copy per-window rootless frame encode & Noise encryption.
///
/// Security & Zero-Copy Invariants:
///   1. STRICT AUTHORIZATION GATE: If `wid` is NOT authorized & mapped on `peerId`,
///      fails closed BEFORE touching `VideoCodecSvc` (0 encoded frames, 0 bytes sent!).
///   2. DIRTY-RECT / DAMAGE PACING: Empty damage (when keyframe already sent) or
///      frames faster than `MinFrameIntervalUs` are skipped cleanly without encode work.
///   3. ZERO MANAGED PIXEL COPIES: `VideoCodecSvc.clientEncodeZeroCopy` operates
///      directly on the off-heap surface `BufH`/`KPtr`/`DmaAddr` and off-heap
///      bitstream `BufH`/`KPtr`/`DmaAddr` (`bsCopies = 0, pxCopies = 0`).
let encodeAndSealWindowFrame
    (svc: RemoteBridgeService)
    (peerId: PeerId)
    (wid: WindowId)
    (damage: DamageRect)
    (ptsUs: uint64)
    (forceKeyframe: bool)
    : Result<byte[] option, string> =
    if not (isWindowMappedOnPeer svc.Display wid peerId) then
        svc.Telemetry.BlockedUnauthorizedFrames <- svc.Telemetry.BlockedUnauthorizedFrames + 1L
        Result.Error "window_not_authorized_for_peer"
    else
        match findPeerSession svc peerId with
        | None ->
            svc.Telemetry.BlockedUnauthorizedFrames <- svc.Telemetry.BlockedUnauthorizedFrames + 1L
            Result.Error "peer_session_not_active"
        | Some sess ->
            match findWindow svc.Display wid with
            | None -> Result.Error "window_not_found"
            | Some win ->
                match ensureWindowStream svc sess wid win.Generation win.Geometry.W win.Geometry.H with
                | Result.Error e -> Result.Error e
                | Result.Ok stream ->
                    let needKey = forceKeyframe || not stream.HasEncodedKeyframe
                    let emptyDamage = damage.W <= 0 || damage.H <= 0
                    let tooSoon =
                        not needKey
                        && stream.LastPtsUs > 0UL
                        && ptsUs >= stream.LastPtsUs
                        && (ptsUs - stream.LastPtsUs) < sess.Config.MinFrameIntervalUs
                    if (emptyDamage && not needKey) || tooSoon then
                        stream.FramesSkippedUnchanged <- stream.FramesSkippedUnchanged + 1L
                        svc.Telemetry.SkippedUnchangedFrames <- svc.Telemetry.SkippedUnchangedFrames + 1L
                        Result.Ok None
                    else
                        let encDesc : EncodeFrameDesc = {
                            SessionId = stream.CodecClient.SessionId
                            BufHandle = stream.Buffers.SurfaceBufHandle
                            Width = stream.Width
                            Height = stream.Height
                            YStride = stream.Width * 4
                            UvOffset = 0
                            UvStride = 0
                            PixelFormat = Bgra8
                            PtsNs = int64 ptsUs * 1000L * 1L<ns>
                            Flags = if needKey then SUBMIT_FLAG_FORCE_IDR else SUBMIT_FLAG_NONE
                        }
                        match clientEncodeZeroCopy stream.CodecClient encDesc stream.Buffers.BitstreamBufHandle with
                        | CodecErr _ -> Result.Error "videocodec_encode_failed"
                        | CodecOk pktLease ->
                            let bsLen = int pktLease.Length
                            if bsLen <= 0 || bsLen > RDB_MAX_FRAME_PAYLOAD then
                                Result.Error "videocodec_bad_packet_len"
                            else
                                // Read ONLY the compact compressed NAL bitstream out of off-heap PacketKva
                                // (0 raw pixel copies; VideoCodecSvc bsCopies=0, pxCopies=0!)
                                let nalBytes = Array.zeroCreate<byte> bsLen
                                let offBase = int pktLease.Offset
                                let mutable i = 0
                                while i < bsLen do
                                    nalBytes.[i] <- byte (kRd8 pktLease.PacketKva ((offBase + i) * 1<bytes>) &&& 0xFF)
                                    i <- i + 1
                                let seq = stream.NextSeq
                                stream.NextSeq <- seq + 1u
                                stream.LastPtsUs <- ptsUs
                                if pktLease.IsKeyframe then stream.HasEncodedKeyframe <- true
                                stream.FramesEncoded <- stream.FramesEncoded + 1L
                                svc.Telemetry.EncodedWindowFrames <- svc.Telemetry.EncodedWindowFrames + 1L
                                let msg =
                                    WindowFrame (
                                        windowIdValue wid,
                                        win.Generation,
                                        seq,
                                        ptsUs,
                                        stream.Codec,
                                        pktLease.IsKeyframe,
                                        damage.X,
                                        damage.Y,
                                        damage.W,
                                        damage.H,
                                        nalBytes)
                                match sealForSession sess msg with
                                | Result.Error e -> Result.Error e
                                | Result.Ok env -> Result.Ok (Some env)

// ============================================================================
// Explicit One-Shot Paste-Only Clipboard Grant (ZERO Ambient Broadcast!)
// ============================================================================

/// Trusted host seat grants ONE single-shot paste payload scoped strictly to
/// `(peerId, targetWid)`. Never broadcasts clipboard ambiently!
let grantOneShotPaste
    (svc: RemoteBridgeService)
    (seat: TrustedSeatToken)
    (peerId: PeerId)
    (targetWid: WindowId)
    (mime: string)
    (payload: byte[])
    : Result<uint64, string> =
    if not (isTrustedSeatValid svc.Display seat) then
        svc.Telemetry.RejectedAmbientClipboard <- svc.Telemetry.RejectedAmbientClipboard + 1L
        Result.Error "invalid_seat_token"
    elif not (isWindowMappedOnPeer svc.Display targetWid peerId) then
        svc.Telemetry.RejectedAmbientClipboard <- svc.Telemetry.RejectedAmbientClipboard + 1L
        Result.Error "paste_target_window_not_authorized"
    else
        match findPeerSession svc peerId with
        | None -> Result.Error "peer_session_not_active"
        | Some sess ->
            let gid = svc.NextPasteGrantId
            svc.NextPasteGrantId <- gid + 1UL
            sess.PendingPaste <-
                Some {
                    GrantId = gid
                    PeerId = peerId
                    TargetWindowId = targetWid
                    Mime = mime
                    Payload = Array.copy payload
                    Consumed = false
                }
            Result.Ok gid

// ============================================================================
// Inbound Encrypted Packet Handling (Noise Decrypt + Zero-Trust Confinement)
// ============================================================================

/// Decrypt, authenticate, anti-replay check, and dispatch one encrypted packet
/// arriving from `peerId`. Optionally returns a sealed reply envelope (e.g.
/// `PeerHelloAck` or an explicitly-approved `ClipboardPasteGrant`).
let handleEncryptedPeerPacket
    (svc: RemoteBridgeService)
    (peerId: PeerId)
    (envelope: byte[])
    : Result<byte[] option, string> =
    match findPeerSession svc peerId with
    | None ->
        svc.Telemetry.RejectedCryptoPackets <- svc.Telemetry.RejectedCryptoPackets + 1L
        Result.Error "peer_session_not_authenticated"
    | Some sess ->
        match openPeerMsg sess.Transport envelope with
        | Result.Error e ->
            if e = "noise_replay_rejected" then
                svc.Telemetry.RejectedReplayPackets <- svc.Telemetry.RejectedReplayPackets + 1L
            else
                svc.Telemetry.RejectedCryptoPackets <- svc.Telemetry.RejectedCryptoPackets + 1L
            Result.Error e
        | Result.Ok msg ->
            sess.PacketsReceived <- sess.PacketsReceived + 1L
            match msg with
            | PeerHello (_name, slotHint, w, h, dpi, _codecsMask) ->
                let ack = PeerHelloAck (RDB_PROTOCOL_VERSION, slotHint, w, h, dpi)
                match sealForSession sess ack with
                | Result.Ok pkt -> Result.Ok (Some pkt)
                | Result.Error e -> Result.Error e
            | WindowFrameAck (rawWid, seq) ->
                match findWindowStream sess (WindowId rawWid) with
                | Some st -> st.LastAckedSeq <- seq
                | None -> ()
                Result.Ok None
            | ClipboardPasteRequest (rawWid, gen) ->
                let wid = WindowId rawWid
                match sess.PendingPaste with
                | Some ticket when
                    not ticket.Consumed
                    && windowIdEquals ticket.TargetWindowId wid
                    && isWindowMappedOnPeer svc.Display wid peerId ->
                    match findWindow svc.Display wid with
                    | Some w when w.Generation = gen ->
                        ticket.Consumed <- true
                        sess.PendingPaste <- None
                        svc.Telemetry.PasteGrantsDelivered <- svc.Telemetry.PasteGrantsDelivered + 1L
                        let grantMsg = ClipboardPasteGrant (ticket.GrantId, ticket.Mime, ticket.Payload)
                        match sealForSession sess grantMsg with
                        | Result.Ok pkt -> Result.Ok (Some pkt)
                        | Result.Error e -> Result.Error e
                    | _ ->
                        svc.Telemetry.RejectedAmbientClipboard <- svc.Telemetry.RejectedAmbientClipboard + 1L
                        Result.Error "paste_generation_mismatch"
                | _ ->
                    // Ambient or unapproved clipboard request: ALWAYS fail closed!
                    svc.Telemetry.RejectedAmbientClipboard <- svc.Telemetry.RejectedAmbientClipboard + 1L
                    handleRemotePeerMessage svc.Display peerId msg |> ignore
                    Result.Error "remote_ambient_clipboard_forbidden"
            | _ ->
                match handleRemotePeerMessage svc.Display peerId msg with
                | Result.Ok () -> Result.Ok None
                | Result.Error e -> Result.Error e

// ============================================================================
// Live Peer Revocation (Instant Teardown of Streams, Leases & Noise Keys)
// ============================================================================

/// Live revoke `peerId`: sends a final sealed `PeerRevoke` packet (if live),
/// tears down every per-window `VideoCodec/1` session (0 leaked buffers/leases),
/// strips `peerId` from every window in `VirtualDisplay`, snaps windows back
/// to Monitor A, clears pending paste tickets, and zeroizes Noise transport keys!
let revokePeerSession (svc: RemoteBridgeService) (peerId: PeerId) : byte[] option =
    let mutable finalRevokePkt : byte[] option = None
    match findPeerSession svc peerId with
    | Some sess ->
        match sealForSession sess (PeerRevoke UNMAP_REASON_REVOKED) with
        | Result.Ok pkt -> finalRevokePkt <- Some pkt
        | Result.Error _ -> ()
        // Tear down every active VideoCodec/1 stream for this peer (0 leaks!)
        while sess.Streams.Count > 0 do
            let wid = sess.Streams.[0].WindowId
            teardownWindowStream svc sess wid |> ignore
        sess.PendingPaste <- None
        sess.Connected <- false
        sess.Revoked <- true
        noiseZeroizeTransport sess.Transport
    | None -> ()
    revokePeer svc.Display peerId |> ignore
    // Drain any queued unmap actions for the revoked peer (already torn down)
    drainBridgeActions svc.Display |> ignore
    finalRevokePkt

let activeStreamCount (svc: RemoteBridgeService) : int =
    let mutable n = 0
    let mutable i = 0
    while i < svc.Sessions.Count do
        if not svc.Sessions.[i].Revoked then
            n <- n + svc.Sessions.[i].Streams.Count
        i <- i + 1
    n
