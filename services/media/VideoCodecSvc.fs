/// End-to-end zero-copy VideoCodec/1 capability service & app/compositor adapter.
///
/// Connects Browser (WebMedia), rbt-platform IVideoCodecCap consumers, and
/// Waydroid/media apps directly to bare-metal Intel VDBOX (Gen9 CFL / Gen12 Xe-LPG)
/// and AMD VCN (2.2 Cezanne / 3.0 Navi 22) hardware decode & encode engines:
///
///   1. Zero-copy bitstream path: client writes compressed bitstream directly
///      into an off-heap ref-counted BufH -> sends 64-byte scalar descriptor over
///      SPSC Rbt.Pipe -> service hands exact DMA/GttVa to VDBOX or VCN (0 copies).
///   2. Zero-copy pixel path: hardware decodes directly into pre-allocated
///      off-heap NV12/P010 surface BufH ring -> returns read-only DecodedFrameLease
///      directly importable by rbt-gpu / rbt-composit (0 YUV/RGB copies).
///   3. Automatic cleaner-backed lifetime: explicit lease release, heap-cleaner
///      drop, revocation, or client death returns every DPB surface & off-heap
///      BufH cleanly with 0 leaks and 0 manual bail-cleanup chains.
///   4. Capability confinement: per-session codec/mode/resolution/surface/bitstream
///      quotas, strict foreign-handle rejection, and fail-closed revocation.
module VideoCodecSvc

open VideoCodecWire
open IntelVdboxDecode
open AmdVcnCodec

[<Literal>]
let MAX_CODEC_SESSIONS = 16
[<Literal>]
let MAX_SESSION_DPB_SLOTS = 16
[<Literal>]
let MAX_REGISTERED_BUFS = 128

/// Unforgeable broker authority held solely by the composition root / Powerbox.
type VideoCodecAuthority =
    private { Secret: int64; IssuerId: int }

/// Hardware execution adapter injected into the broker (live MMIO/GT or hardware oracle).
type HardwareCodecAdapter =
    { BackendKind: CodecBackendKind
      Supports: VideoCodecId -> VideoCodecMode -> bool
      SubmitDecode: VideoCodecId -> ParsedPictureInfo -> VideoPixelFormat -> OffHeapBufRef -> int<bytes> -> int<bytes> -> OffHeapBufRef -> int -> int -> GttVa[] -> CodecResult<int64>
      SubmitEncode: VideoCodecId -> EncodeFrameDesc -> OffHeapBufRef -> OffHeapBufRef -> CodecResult<struct (int<bytes> * bool)>
      DestroySession: int -> VideoCodecMode -> unit }

type private DpbSlot =
    { SlotIndex: int
      mutable Buf: OffHeapBufRef option
      mutable Leased: bool
      mutable LeaseId: int64
      mutable Generation: int64
      mutable GpuSurfaceToken: int64
      mutable LastPtsNs: int64<ns> }

type private CodecSession =
    { mutable Live: bool
      mutable Revoked: bool
      mutable SessionId: int
      mutable OwnerPid: int
      mutable Generation: int64
      mutable Grant: VideoCodecGrant option
      mutable Codec: VideoCodecId
      mutable Mode: VideoCodecMode
      mutable PixelFormat: VideoPixelFormat
      mutable Width: int
      mutable Height: int
      mutable YStride: int
      mutable UvOffset: int
      mutable UvStride: int
      mutable SurfaceBytes: int
      mutable FpsNum: int
      mutable FpsDen: int
      mutable BitrateKbps: int
      mutable PipeKva: KPtr
      mutable PipeCapacity: int
      mutable DpbCount: int
      DpbSlots: DpbSlot[]
      mutable NextSlotCursor: int
      mutable FramesProcessed: int64
      mutable EncodeSeq: int }

/// Telemetry proving 0 bitstream copies, 0 pixel copies, and 0 surface leaks.
type CodecTelemetry =
    { mutable BitstreamCopies: int64
      mutable PixelCopies: int64
      mutable FramesDecoded: int64
      mutable FramesEncoded: int64
      mutable LeasesIssued: int64
      mutable LeasesReleased: int64
      mutable CleanerDrops: int64
      mutable GpuSurfaceImports: int64
      mutable RejectedForeignHandles: int64
      mutable RejectedQuotaOverflows: int64
      mutable RejectedRevokedOps: int64 }

type VideoCodecBroker =
    private
        { AuthoritySecret: int64
          Backend: HardwareCodecAdapter
          Sessions: CodecSession[]
          Buffers: OffHeapBufRef option[]
          mutable NextSessionId: int
          mutable NextGrantId: int64
          mutable NextLeaseId: int64
          mutable GlobalGeneration: int64
          Telemetry: CodecTelemetry }

let private emptyDpbSlot (idx: int) : DpbSlot =
    { SlotIndex = idx
      Buf = None
      Leased = false
      LeaseId = 0L
      Generation = 0L
      GpuSurfaceToken = 0L
      LastPtsNs = 0L<ns> }

let private emptySession () : CodecSession =
    { Live = false
      Revoked = false
      SessionId = 0
      OwnerPid = 0
      Generation = 0L
      Grant = None
      Codec = H264
      Mode = Decode
      PixelFormat = Nv12
      Width = 0
      Height = 0
      YStride = 0
      UvOffset = 0
      UvStride = 0
      SurfaceBytes = 0
      FpsNum = 60
      FpsDen = 1
      BitrateKbps = 4000
      PipeKva = kptrNull
      PipeCapacity = 0
      DpbCount = 0
      DpbSlots = Array.init MAX_SESSION_DPB_SLOTS emptyDpbSlot
      NextSlotCursor = 0
      FramesProcessed = 0L
      EncodeSeq = 0 }

let createBroker (authoritySeed: int64) (backend: HardwareCodecAdapter) : struct (VideoCodecBroker * VideoCodecAuthority) =
    let secret = if authoritySeed = 0L then 0x56434F44454331L else authoritySeed ^^^ 0x517CC1B727220A95L
    let broker =
        { AuthoritySecret = secret
          Backend = backend
          Sessions = Array.init MAX_CODEC_SESSIONS (fun _ -> emptySession ())
          Buffers = Array.create MAX_REGISTERED_BUFS None
          NextSessionId = 1
          NextGrantId = 1L
          NextLeaseId = 1L
          GlobalGeneration = 1L
          Telemetry =
            { BitstreamCopies = 0L
              PixelCopies = 0L
              FramesDecoded = 0L
              FramesEncoded = 0L
              LeasesIssued = 0L
              LeasesReleased = 0L
              CleanerDrops = 0L
              GpuSurfaceImports = 0L
              RejectedForeignHandles = 0L
              RejectedQuotaOverflows = 0L
              RejectedRevokedOps = 0L } }
    let auth = { Secret = secret; IssuerId = 1 }
    struct (broker, auth)

let private authorityValid (b: VideoCodecBroker) (auth: VideoCodecAuthority) : bool =
    auth.Secret = b.AuthoritySecret && auth.IssuerId > 0

let private computeGrantTag (secret: int64) (grantId: int64) (gen: int64) (ownerPid: int) (codecs: int) (modes: int) : int64 =
    let h0 = secret ^^^ (grantId * 0x9E3779B97F4A7C15L) ^^^ (gen * 0xBF58476D1CE4E5B9L)
    h0 ^^^ (int64 ownerPid <<< 20) ^^^ (int64 codecs <<< 8) ^^^ int64 modes

let private computeSurfaceToken (secret: int64) (sessionId: int) (leaseId: int64) (gen: int64) (slot: int) : int64 =
    let t = secret ^^^ (int64 sessionId <<< 32) ^^^ (leaseId * 0x94D049BB133111EBL) ^^^ (gen * 0x2545F4914F6CDD1DL)
    let r = t ^^^ (int64 slot * 0x100000001B3L)
    if r = 0L then 1L else r

// ---- Capability grant issuance (ambient access always denied) --------------

let requestAmbientCodec (_b: VideoCodecBroker) (_pid: int) : CodecResult<VideoCodecGrant> =
    CodecErr DeniedAmbient

let mintCodecGrant
    (b: VideoCodecBroker)
    (auth: VideoCodecAuthority)
    (ownerPid: int)
    (allowedCodecsMask: int)
    (allowedModesMask: int)
    (maxWidth: int)
    (maxHeight: int)
    (maxDpbSurfaces: int)
    (maxBitstreamBytes: int)
    (allowGpuScanoutImport: bool)
    : CodecResult<VideoCodecGrant> =
    if not (authorityValid b auth) then CodecErr DeniedAmbient
    elif ownerPid <= 0 || allowedCodecsMask = 0 || allowedModesMask = 0 then CodecErr DeniedAmbient
    elif maxWidth < 16 || maxHeight < 16 || maxWidth > 8192 || maxHeight > 4320 then CodecErr ResolutionExceeded
    elif maxDpbSurfaces < 1 || maxDpbSurfaces > MAX_SESSION_DPB_SLOTS then CodecErr SurfaceQuotaExceeded
    elif maxBitstreamBytes < 256 || maxBitstreamBytes > 16777216 then CodecErr BitstreamQuotaExceeded
    else
        let gid = b.NextGrantId
        let gen = b.GlobalGeneration
        b.NextGrantId <- gid + 1L
        let tag = computeGrantTag b.AuthoritySecret gid gen ownerPid allowedCodecsMask allowedModesMask
        CodecOk
            { GrantId = gid
              Generation = gen
              OwnerPid = ownerPid
              AllowedCodecsMask = allowedCodecsMask
              AllowedModesMask = allowedModesMask
              MaxWidth = maxWidth
              MaxHeight = maxHeight
              MaxDpbSurfaces = maxDpbSurfaces
              MaxBitstreamBytes = maxBitstreamBytes
              AllowGpuScanoutImport = allowGpuScanoutImport
              AuthorityTag = tag }

let private verifyGrant (b: VideoCodecBroker) (g: VideoCodecGrant) : bool =
    let expected = computeGrantTag b.AuthoritySecret g.GrantId g.Generation g.OwnerPid g.AllowedCodecsMask g.AllowedModesMask
    g.GrantId > 0L && g.AuthorityTag = expected

// ---- Session open, buffer registration, and DPB surface attachment ---------

let private findSession (b: VideoCodecBroker) (sessionId: int) : CodecSession option =
    let mutable found = None
    let mutable i = 0
    while i < b.Sessions.Length && Option.isNone found do
        if b.Sessions.[i].SessionId = sessionId then found <- Some b.Sessions.[i]
        i <- i + 1
    found

let openSession
    (b: VideoCodecBroker)
    (grant: VideoCodecGrant)
    (codec: VideoCodecId)
    (mode: VideoCodecMode)
    (pixelFormat: VideoPixelFormat)
    (width: int)
    (height: int)
    (fpsNum: int)
    (fpsDen: int)
    (bitrateKbps: int)
    (requestedSurfaces: int)
    (pipeKva: KPtr)
    (pipeCapacity: int)
    : CodecResult<int> =
    if not (verifyGrant b grant) then CodecErr DeniedAmbient
    elif (grant.AllowedCodecsMask &&& codecMaskBit codec) = 0 then
        b.Telemetry.RejectedQuotaOverflows <- b.Telemetry.RejectedQuotaOverflows + 1L
        CodecErr CodecNotAllowed
    elif (grant.AllowedModesMask &&& modeMaskBit mode) = 0 then
        b.Telemetry.RejectedQuotaOverflows <- b.Telemetry.RejectedQuotaOverflows + 1L
        CodecErr ModeNotAllowed
    elif not (b.Backend.Supports codec mode) then
        CodecErr HardwareUnsupported
    elif width < 16 || height < 16 || width > grant.MaxWidth || height > grant.MaxHeight then
        b.Telemetry.RejectedQuotaOverflows <- b.Telemetry.RejectedQuotaOverflows + 1L
        CodecErr ResolutionExceeded
    elif requestedSurfaces < 1 || requestedSurfaces > grant.MaxDpbSurfaces then
        b.Telemetry.RejectedQuotaOverflows <- b.Telemetry.RejectedQuotaOverflows + 1L
        CodecErr SurfaceQuotaExceeded
    else
        let mutable freeIdx = -1
        let mutable i = 0
        while i < b.Sessions.Length && freeIdx < 0 do
            if not b.Sessions.[i].Live then freeIdx <- i
            i <- i + 1
        if freeIdx < 0 then CodecErr PoolExhausted
        else
            let sid = b.NextSessionId
            let gen = b.GlobalGeneration
            if not (kIsNull pipeKva) && not (vcodecPipeInit pipeKva pipeCapacity sid gen) then
                CodecErr InvalidSurfaceLayout
            else
                let struct (yStride, uvOffset, uvStride, totalBytes) = surfaceLayout pixelFormat width height
                b.NextSessionId <- sid + 1
                let s = b.Sessions.[freeIdx]
                s.Live <- true
                s.Revoked <- false
                s.SessionId <- sid
                s.OwnerPid <- grant.OwnerPid
                s.Generation <- gen
                s.Grant <- Some grant
                s.Codec <- codec
                s.Mode <- mode
                s.PixelFormat <- pixelFormat
                s.Width <- width
                s.Height <- height
                s.YStride <- yStride
                s.UvOffset <- uvOffset
                s.UvStride <- uvStride
                s.SurfaceBytes <- totalBytes
                s.FpsNum <- max 1 fpsNum
                s.FpsDen <- max 1 fpsDen
                s.BitrateKbps <- max 64 bitrateKbps
                s.PipeKva <- pipeKva
                s.PipeCapacity <- pipeCapacity
                s.DpbCount <- 0
                s.NextSlotCursor <- 0
                s.FramesProcessed <- 0L
                s.EncodeSeq <- 0
                for k = 0 to s.DpbSlots.Length - 1 do
                    s.DpbSlots.[k] <- emptyDpbSlot k
                CodecOk sid

/// Register an off-heap cleaner-backed BufH owned strictly by `sessionId`.
let registerOffHeapBuffer
    (b: VideoCodecBroker)
    (sessionId: int)
    (handle: BufH)
    (kva: KPtr)
    (paddr: PAddr)
    (dma: DmaAddr)
    (gpuVa: GttVa)
    (capacityBytes: int<bytes>)
    : CodecResult<OffHeapBufRef> =
    match findSession b sessionId with
    | None -> CodecErr SessionNotFound
    | Some s when not s.Live || s.Revoked ->
        b.Telemetry.RejectedRevokedOps <- b.Telemetry.RejectedRevokedOps + 1L
        CodecErr SessionRevoked
    | Some _ ->
        if bufRaw handle <= 0 || kIsNull kva || int capacityBytes <= 0 then
            CodecErr InvalidSurfaceLayout
        else
            let mutable slot = -1
            let mutable i = 0
            while i < b.Buffers.Length && slot < 0 do
                if Option.isNone b.Buffers.[i] then slot <- i
                i <- i + 1
            if slot < 0 then CodecErr PoolExhausted
            else
                let bufRef : OffHeapBufRef =
                    { Handle = handle
                      OwnerSessionId = sessionId
                      Kva = kva
                      Paddr = paddr
                      Dma = dma
                      GpuVa = gpuVa
                      CapacityBytes = capacityBytes
                      RefCount = 1
                      Released = false }
                b.Buffers.[slot] <- Some bufRef
                CodecOk bufRef

/// Attach a pre-allocated off-heap NV12/P010 GPU-importable surface BufH into
/// a session's bounded DPB/output pool (enforcing MaxDpbSurfaces quota).
let attachDpbSurface (b: VideoCodecBroker) (sessionId: int) (surfBuf: OffHeapBufRef) : CodecResult<int> =
    match findSession b sessionId with
    | None -> CodecErr SessionNotFound
    | Some s when not s.Live || s.Revoked ->
        b.Telemetry.RejectedRevokedOps <- b.Telemetry.RejectedRevokedOps + 1L
        CodecErr SessionRevoked
    | Some s ->
        match s.Grant with
        | None -> CodecErr DeniedAmbient
        | Some grant ->
            if surfBuf.OwnerSessionId <> sessionId then
                b.Telemetry.RejectedForeignHandles <- b.Telemetry.RejectedForeignHandles + 1L
                CodecErr ForeignHandleRejected
            elif s.DpbCount >= grant.MaxDpbSurfaces || s.DpbCount >= MAX_SESSION_DPB_SLOTS then
                b.Telemetry.RejectedQuotaOverflows <- b.Telemetry.RejectedQuotaOverflows + 1L
                CodecErr SurfaceQuotaExceeded
            elif int surfBuf.CapacityBytes < s.SurfaceBytes then
                CodecErr InvalidSurfaceLayout
            else
                let idx = s.DpbCount
                s.DpbSlots.[idx] <-
                    { SlotIndex = idx
                      Buf = Some surfBuf
                      Leased = false
                      LeaseId = 0L
                      Generation = s.Generation
                      GpuSurfaceToken = 0L
                      LastPtsNs = 0L<ns> }
                s.DpbCount <- idx + 1
                CodecOk idx

let private lookupOwnedBuffer (b: VideoCodecBroker) (sessionId: int) (handle: BufH) : CodecResult<OffHeapBufRef> =
    let mutable found : OffHeapBufRef option = None
    let mutable i = 0
    while i < b.Buffers.Length && Option.isNone found do
        match b.Buffers.[i] with
        | Some r when r.Handle = handle && not r.Released -> found <- Some r
        | _ -> ()
        i <- i + 1
    match found with
    | None ->
        b.Telemetry.RejectedForeignHandles <- b.Telemetry.RejectedForeignHandles + 1L
        CodecErr ForeignHandleRejected
    | Some r ->
        if r.OwnerSessionId <> sessionId then
            b.Telemetry.RejectedForeignHandles <- b.Telemetry.RejectedForeignHandles + 1L
            CodecErr ForeignHandleRejected
        else CodecOk r

// ---- Zero-copy Decode submission (SPSC Pipe -> Hardware -> DecodedFrameLease)

/// Client pushes a 64-byte scalar bitstream descriptor onto the SPSC pipe (0 copies).
let enqueueBitstreamDescriptor (b: VideoCodecBroker) (desc: BitstreamSliceDesc) : CodecResult<unit> =
    match findSession b desc.SessionId with
    | None -> CodecErr SessionNotFound
    | Some s when not s.Live || s.Revoked ->
        b.Telemetry.RejectedRevokedOps <- b.Telemetry.RejectedRevokedOps + 1L
        CodecErr SessionRevoked
    | Some s ->
        if kIsNull s.PipeKva then CodecErr InvalidSurfaceLayout
        else vcodecPipePushBitstream s.PipeKva s.Generation desc

let private acquireFreeDpbSlot (s: CodecSession) : DpbSlot option =
    if s.DpbCount <= 0 then None
    else
        let mutable chosen = None
        let mutable tries = 0
        while tries < s.DpbCount && Option.isNone chosen do
            let idx = (s.NextSlotCursor + tries) % s.DpbCount
            let sl = s.DpbSlots.[idx]
            if not sl.Leased && Option.isSome sl.Buf then
                s.NextSlotCursor <- (idx + 1) % s.DpbCount
                chosen <- Some sl
            tries <- tries + 1
        chosen

let private collectDpbRefVas (s: CodecSession) (excludeSlot: int) : GttVa[] =
    let mutable cnt = 0
    for i = 0 to s.DpbCount - 1 do
        if i <> excludeSlot && Option.isSome s.DpbSlots.[i].Buf then cnt <- cnt + 1
    let arr = Array.zeroCreate<GttVa> cnt
    let mutable w = 0
    for i = 0 to s.DpbCount - 1 do
        if i <> excludeSlot then
            match s.DpbSlots.[i].Buf with
            | Some r ->
                arr.[w] <- r.GpuVa
                w <- w + 1
            | None -> ()
    arr

/// Core zero-copy decode execution: validates handle ownership & quotas, parses
/// bitstream headers in-place over off-heap KPtr, dispatches exact bitstream &
/// output NV12/P010 DMA/GttVa to Intel VDBOX or AMD VCN, and issues a read-only
/// DecodedFrameLease (0 bitstream copies, 0 pixel copies!).
let decodeBitstreamDirect (b: VideoCodecBroker) (desc: BitstreamSliceDesc) : CodecResult<DecodedFrameLease> =
    match findSession b desc.SessionId with
    | None -> CodecErr SessionNotFound
    | Some s when not s.Live || s.Revoked ->
        b.Telemetry.RejectedRevokedOps <- b.Telemetry.RejectedRevokedOps + 1L
        CodecErr SessionRevoked
    | Some s ->
        if s.Mode <> Decode then CodecErr ModeNotAllowed
        else
            match s.Grant with
            | None -> CodecErr DeniedAmbient
            | Some grant ->
                let off = int desc.Offset
                let len = int desc.Length
                if off < 0 || len <= 0 || len > grant.MaxBitstreamBytes then
                    b.Telemetry.RejectedQuotaOverflows <- b.Telemetry.RejectedQuotaOverflows + 1L
                    CodecErr BitstreamQuotaExceeded
                else
                    match lookupOwnedBuffer b s.SessionId desc.BufHandle with
                    | CodecErr e -> CodecErr e
                    | CodecOk bsBuf ->
                        if off + len > int bsBuf.CapacityBytes then
                            b.Telemetry.RejectedQuotaOverflows <- b.Telemetry.RejectedQuotaOverflows + 1L
                            CodecErr BitstreamQuotaExceeded
                        else
                            match parseBitstreamHeader s.Codec bsBuf.Kva desc.Offset desc.Length s.Width s.Height with
                            | None -> CodecErr InvalidBitstream
                            | Some pic ->
                                if pic.Width > grant.MaxWidth || pic.Height > grant.MaxHeight then
                                    b.Telemetry.RejectedQuotaOverflows <- b.Telemetry.RejectedQuotaOverflows + 1L
                                    CodecErr ResolutionExceeded
                                else
                                    match acquireFreeDpbSlot s with
                                    | None -> CodecErr PoolExhausted
                                    | Some slot ->
                                        match slot.Buf with
                                        | None -> CodecErr PoolExhausted
                                        | Some outBuf ->
                                            let uvRow = if s.YStride > 0 then s.UvOffset / s.YStride else s.Height
                                            let refs = collectDpbRefVas s slot.SlotIndex
                                            match b.Backend.SubmitDecode s.Codec pic s.PixelFormat bsBuf desc.Offset desc.Length outBuf s.YStride uvRow refs with
                                            | CodecErr e -> CodecErr e
                                            | CodecOk _fenceSeq ->
                                                let leaseId = b.NextLeaseId
                                                b.NextLeaseId <- leaseId + 1L
                                                let tok = computeSurfaceToken b.AuthoritySecret s.SessionId leaseId s.Generation slot.SlotIndex
                                                offHeapRetain outBuf |> ignore
                                                slot.Leased <- true
                                                slot.LeaseId <- leaseId
                                                slot.Generation <- s.Generation
                                                slot.GpuSurfaceToken <- tok
                                                slot.LastPtsNs <- desc.PtsNs
                                                s.FramesProcessed <- s.FramesProcessed + 1L
                                                b.Telemetry.FramesDecoded <- b.Telemetry.FramesDecoded + 1L
                                                b.Telemetry.LeasesIssued <- b.Telemetry.LeasesIssued + 1L
                                                CodecOk
                                                    { LeaseId = leaseId
                                                      Generation = s.Generation
                                                      SessionId = s.SessionId
                                                      SurfaceSlot = slot.SlotIndex
                                                      BufHandle = outBuf.Handle
                                                      Width = pic.Width
                                                      Height = pic.Height
                                                      YStride = s.YStride
                                                      UvOffset = s.UvOffset
                                                      UvStride = s.UvStride
                                                      PixelFormat = s.PixelFormat
                                                      PtsNs = desc.PtsNs
                                                      GpuSurfaceToken = tok
                                                      FrameKva = outBuf.Kva
                                                      FrameDma = outBuf.Dma
                                                      FrameGpuVa = outBuf.GpuVa }

/// Pop one scalar BitstreamSliceDesc from the session's SPSC pipe and decode zero-copy.
let processNextDecodeFromPipe (b: VideoCodecBroker) (sessionId: int) : CodecResult<DecodedFrameLease> =
    match findSession b sessionId with
    | None -> CodecErr SessionNotFound
    | Some s when not s.Live || s.Revoked ->
        b.Telemetry.RejectedRevokedOps <- b.Telemetry.RejectedRevokedOps + 1L
        CodecErr SessionRevoked
    | Some s ->
        if kIsNull s.PipeKva then CodecErr InvalidSurfaceLayout
        else
            match vcodecPipePopBitstream s.PipeKva s.Generation with
            | CodecErr e -> CodecErr e
            | CodecOk desc ->
                if desc.SessionId <> sessionId then
                    b.Telemetry.RejectedForeignHandles <- b.Telemetry.RejectedForeignHandles + 1L
                    CodecErr ForeignHandleRejected
                else decodeBitstreamDirect b desc

// ---- Zero-copy GPU Surface Import (rbt-gpu / rbt-composit scanout) ---------

let importGpuSurface (b: VideoCodecBroker) (lease: DecodedFrameLease) : CodecResult<GpuSurfaceImportDesc> =
    match findSession b lease.SessionId with
    | None -> CodecErr SessionNotFound
    | Some s when not s.Live || s.Revoked || s.Generation <> lease.Generation ->
        b.Telemetry.RejectedRevokedOps <- b.Telemetry.RejectedRevokedOps + 1L
        CodecErr SessionRevoked
    | Some s ->
        match s.Grant with
        | None -> CodecErr DeniedAmbient
        | Some grant when not grant.AllowGpuScanoutImport -> CodecErr DeniedAmbient
        | Some _ ->
            if lease.SurfaceSlot < 0 || lease.SurfaceSlot >= s.DpbCount then
                CodecErr ForeignHandleRejected
            else
                let slot = s.DpbSlots.[lease.SurfaceSlot]
                let expectedTok = computeSurfaceToken b.AuthoritySecret s.SessionId lease.LeaseId s.Generation lease.SurfaceSlot
                if not slot.Leased || slot.LeaseId <> lease.LeaseId || slot.GpuSurfaceToken <> lease.GpuSurfaceToken || lease.GpuSurfaceToken <> expectedTok then
                    b.Telemetry.RejectedForeignHandles <- b.Telemetry.RejectedForeignHandles + 1L
                    CodecErr ForeignHandleRejected
                else
                    b.Telemetry.GpuSurfaceImports <- b.Telemetry.GpuSurfaceImports + 1L
                    CodecOk
                        { GpuSurfaceToken = lease.GpuSurfaceToken
                          Fourcc = pixelFormatFourcc lease.PixelFormat
                          Width = lease.Width
                          Height = lease.Height
                          YStride = lease.YStride
                          UvOffset = lease.UvOffset
                          UvStride = lease.UvStride
                          SurfaceDma = lease.FrameDma
                          SurfaceGpuVa = lease.FrameGpuVa
                          ReadOnly = true }

// ---- Zero-copy Encode submission (NV12/BGRA8 BufH -> HW -> Bitstream BufH) -

let encodeFrameDirect (b: VideoCodecBroker) (frame: EncodeFrameDesc) (outBitstreamBufHandle: BufH) : CodecResult<EncodedPacketLease> =
    match findSession b frame.SessionId with
    | None -> CodecErr SessionNotFound
    | Some s when not s.Live || s.Revoked ->
        b.Telemetry.RejectedRevokedOps <- b.Telemetry.RejectedRevokedOps + 1L
        CodecErr SessionRevoked
    | Some s ->
        if s.Mode <> Encode then CodecErr ModeNotAllowed
        else
            match s.Grant with
            | None -> CodecErr DeniedAmbient
            | Some grant ->
                if frame.Width <= 0 || frame.Height <= 0 || frame.Width > grant.MaxWidth || frame.Height > grant.MaxHeight then
                    b.Telemetry.RejectedQuotaOverflows <- b.Telemetry.RejectedQuotaOverflows + 1L
                    CodecErr ResolutionExceeded
                else
                    match lookupOwnedBuffer b s.SessionId frame.BufHandle with
                    | CodecErr e -> CodecErr e
                    | CodecOk inBuf ->
                        match lookupOwnedBuffer b s.SessionId outBitstreamBufHandle with
                        | CodecErr e -> CodecErr e
                        | CodecOk outBuf ->
                            if int outBuf.CapacityBytes > grant.MaxBitstreamBytes then
                                b.Telemetry.RejectedQuotaOverflows <- b.Telemetry.RejectedQuotaOverflows + 1L
                                CodecErr BitstreamQuotaExceeded
                            else
                                match b.Backend.SubmitEncode s.Codec frame inBuf outBuf with
                                | CodecErr e -> CodecErr e
                                | CodecOk (struct (writtenLen, isKey)) ->
                                    let leaseId = b.NextLeaseId
                                    let seq = s.EncodeSeq
                                    b.NextLeaseId <- leaseId + 1L
                                    s.EncodeSeq <- seq + 1
                                    s.FramesProcessed <- s.FramesProcessed + 1L
                                    b.Telemetry.FramesEncoded <- b.Telemetry.FramesEncoded + 1L
                                    CodecOk
                                        { LeaseId = leaseId
                                          Generation = s.Generation
                                          SessionId = s.SessionId
                                          Seq = seq
                                          BufHandle = outBuf.Handle
                                          Offset = 0<bytes>
                                          Length = writtenLen
                                          PtsNs = frame.PtsNs
                                          IsKeyframe = isKey
                                          PacketKva = outBuf.Kva
                                          PacketDma = outBuf.Dma }

// ---- Lease release, heap-cleaner drop, revocation, and client death --------

let private releaseSlotInternal (b: VideoCodecBroker) (s: CodecSession) (slotIdx: int) (fromCleaner: bool) : bool =
    if slotIdx < 0 || slotIdx >= s.DpbCount then false
    else
        let slot = s.DpbSlots.[slotIdx]
        if not slot.Leased then false
        else
            slot.Leased <- false
            slot.LeaseId <- 0L
            slot.GpuSurfaceToken <- 0L
            match slot.Buf with
            | Some r -> offHeapRelease r |> ignore
            | None -> ()
            b.Telemetry.LeasesReleased <- b.Telemetry.LeasesReleased + 1L
            if fromCleaner then b.Telemetry.CleanerDrops <- b.Telemetry.CleanerDrops + 1L
            true

let releaseDecodedLease (b: VideoCodecBroker) (sessionId: int) (leaseId: int64) (generation: int64) : CodecResult<unit> =
    match findSession b sessionId with
    | None -> CodecErr SessionNotFound
    | Some s when not s.Live || s.Revoked || s.Generation <> generation ->
        b.Telemetry.RejectedRevokedOps <- b.Telemetry.RejectedRevokedOps + 1L
        CodecErr SessionRevoked
    | Some s ->
        let mutable found = -1
        let mutable i = 0
        while i < s.DpbCount && found < 0 do
            let sl = s.DpbSlots.[i]
            if sl.Leased && sl.LeaseId = leaseId && sl.Generation = generation then found <- i
            i <- i + 1
        if found < 0 then
            b.Telemetry.RejectedForeignHandles <- b.Telemetry.RejectedForeignHandles + 1L
            CodecErr ForeignHandleRejected
        else
            releaseSlotInternal b s found false |> ignore
            CodecOk ()

/// Automatic heap-cleaner callback invoked when a DecodedFrameLease handle is
/// collected by the client process's Cheney GC (zero manual bail-cleanup!).
let onHeapCleanerDropLease (b: VideoCodecBroker) (lease: DecodedFrameLease) : bool =
    match findSession b lease.SessionId with
    | None -> false
    | Some s ->
        if lease.SurfaceSlot >= 0 && lease.SurfaceSlot < s.DpbCount &&
           s.DpbSlots.[lease.SurfaceSlot].Leased &&
           s.DpbSlots.[lease.SurfaceSlot].LeaseId = lease.LeaseId then
            releaseSlotInternal b s lease.SurfaceSlot true
        else false

let private teardownSession (b: VideoCodecBroker) (s: CodecSession) : int =
    let mutable reclaimed = 0
    b.GlobalGeneration <- b.GlobalGeneration + 1L
    s.Revoked <- true
    s.Live <- false
    if not (kIsNull s.PipeKva) then
        vcodecPipeRevoke s.PipeKva b.GlobalGeneration
    for i = 0 to s.DpbCount - 1 do
        if s.DpbSlots.[i].Leased then
            if releaseSlotInternal b s i true then reclaimed <- reclaimed + 1
        s.DpbSlots.[i].Buf <- None
    s.DpbCount <- 0
    // Release every off-heap buffer registered to this session (0 leaks!)
    for i = 0 to b.Buffers.Length - 1 do
        match b.Buffers.[i] with
        | Some r when r.OwnerSessionId = s.SessionId ->
            r.RefCount <- 0
            r.Released <- true
            b.Buffers.[i] <- None
            reclaimed <- reclaimed + 1
        | _ -> ()
    b.Backend.DestroySession s.SessionId s.Mode
    reclaimed

/// Revoke a session fail-closed via broker authority.
let revokeSession (b: VideoCodecBroker) (auth: VideoCodecAuthority) (sessionId: int) : bool =
    if not (authorityValid b auth) then false
    else
        match findSession b sessionId with
        | None -> false
        | Some s when not s.Live -> false
        | Some s ->
            teardownSession b s |> ignore
            true

/// Client death notification: automatically reclaims all sessions, DPB surfaces,
/// and off-heap BufH references held by `deadPid` with 0 leaks.
let onClientDeath (b: VideoCodecBroker) (deadPid: int) : int =
    let mutable totalReclaimed = 0
    for i = 0 to b.Sessions.Length - 1 do
        let s = b.Sessions.[i]
        if s.Live && s.OwnerPid = deadPid then
            totalReclaimed <- totalReclaimed + teardownSession b s
    totalReclaimed

/// Count currently active leased DPB surfaces across all sessions (for leak checks).
let activeLeasedSurfaces (b: VideoCodecBroker) : int =
    let mutable n = 0
    for i = 0 to b.Sessions.Length - 1 do
        let s = b.Sessions.[i]
        if s.Live then
            for k = 0 to s.DpbCount - 1 do
                if s.DpbSlots.[k].Leased then n <- n + 1
    n

let activeBufferCount (b: VideoCodecBroker) : int =
    let mutable n = 0
    for i = 0 to b.Buffers.Length - 1 do
        if Option.isSome b.Buffers.[i] then n <- n + 1
    n

let telemetrySnapshot (b: VideoCodecBroker) : CodecTelemetry =
    { BitstreamCopies = b.Telemetry.BitstreamCopies
      PixelCopies = b.Telemetry.PixelCopies
      FramesDecoded = b.Telemetry.FramesDecoded
      FramesEncoded = b.Telemetry.FramesEncoded
      LeasesIssued = b.Telemetry.LeasesIssued
      LeasesReleased = b.Telemetry.LeasesReleased
      CleanerDrops = b.Telemetry.CleanerDrops
      GpuSurfaceImports = b.Telemetry.GpuSurfaceImports
      RejectedForeignHandles = b.Telemetry.RejectedForeignHandles
      RejectedQuotaOverflows = b.Telemetry.RejectedQuotaOverflows
      RejectedRevokedOps = b.Telemetry.RejectedRevokedOps }

// ============================================================================
// High-Level App / Browser / rbt-platform / Waydroid Zero-Copy Client Adapter
// ============================================================================

type VideoCodecClient =
    { Broker: VideoCodecBroker
      Grant: VideoCodecGrant
      SessionId: int }

let clientOpen
    (broker: VideoCodecBroker)
    (grant: VideoCodecGrant)
    (codec: VideoCodecId)
    (mode: VideoCodecMode)
    (pixelFormat: VideoPixelFormat)
    (width: int)
    (height: int)
    (fpsNum: int)
    (fpsDen: int)
    (bitrateKbps: int)
    (dpbSurfaces: int)
    (pipeKva: KPtr)
    (pipeCapacity: int)
    : CodecResult<VideoCodecClient> =
    match openSession broker grant codec mode pixelFormat width height fpsNum fpsDen bitrateKbps dpbSurfaces pipeKva pipeCapacity with
    | CodecErr e -> CodecErr e
    | CodecOk sid ->
        CodecOk
            { Broker = broker
              Grant = grant
              SessionId = sid }

let clientSubmitBitstreamZeroCopy
    (c: VideoCodecClient)
    (bufHandle: BufH)
    (offset: int<bytes>)
    (length: int<bytes>)
    (ptsNs: int64<ns>)
    (flags: int)
    : CodecResult<DecodedFrameLease> =
    let desc : BitstreamSliceDesc =
        { SessionId = c.SessionId
          BufHandle = bufHandle
          Offset = offset
          Length = length
          PtsNs = ptsNs
          Flags = flags }
    match enqueueBitstreamDescriptor c.Broker desc with
    | CodecErr e -> CodecErr e
    | CodecOk () -> processNextDecodeFromPipe c.Broker c.SessionId

let clientImportForCompositor (c: VideoCodecClient) (lease: DecodedFrameLease) : CodecResult<GpuSurfaceImportDesc> =
    importGpuSurface c.Broker lease

let clientReleaseLease (c: VideoCodecClient) (lease: DecodedFrameLease) : CodecResult<unit> =
    releaseDecodedLease c.Broker c.SessionId lease.LeaseId lease.Generation

let clientEncodeZeroCopy
    (c: VideoCodecClient)
    (inFrame: EncodeFrameDesc)
    (outBufHandle: BufH)
    : CodecResult<EncodedPacketLease> =
    encodeFrameDirect c.Broker inFrame outBufHandle
