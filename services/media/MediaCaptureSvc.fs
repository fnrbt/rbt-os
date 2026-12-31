/// Camera/1 & Mic/1 capability broker service: Powerbox-gated zero-copy capture
/// connecting UVC 1.5 (drivers/usb/uvc.fs) and Intel HDA ISD (drivers/audio/hda_capture.fs)
/// to Ring-3 consumers over shared Rbt.Pipe SPSC rings.
///
/// Security invariants:
///   1. Powerbox-only issuance: ambient Camera/1 or Mic/1 capture is impossible.
///   2. Zero-copy capture:
///        - Camera/1: UVC packets write payload directly into shared CameraPipe
///          ring slots (0 intermediate copies).
///        - Mic/1: HDA ISD BDL points directly at shared MicPipe PCM ring pages
///          and SD_LPIB advances WritePos (0 PCM copies).
///   3. Unspoofable privacy indicators: isCameraActive () / isMicActive () /
///      activeMediaSummary () are owned strictly by the trusted broker and read
///      directly by OsPanel / Prism top bar.
///   4. Instant fail-closed revocation: revokeCamera / revokeMic stop hardware
///      streaming/DMA immediately, bump generation, zeroize ALL shared ring
///      pages (and HDA BDL), clear indicators, and reject all subsequent reads.
module MediaCaptureSvc

open MediaCaptureWire
open Uvc
open HdaCapture

[<Literal>]
let private MAX_CAMERA_GRANTS = 16
[<Literal>]
let private MAX_MIC_GRANTS = 16

/// Unforgeable Powerbox authority held solely by trusted desktop composition.
type MediaPowerboxAuthority =
    private { AuthoritySecret: int64; IssuerId: int }

type private CameraSession =
    { mutable Live: bool
      mutable Revoked: bool
      mutable GrantId: int64
      mutable Generation: int64
      mutable HolderPid: int
      mutable DeviceId: int
      mutable Format: int
      mutable Width: int
      mutable Height: int
      mutable Fps: int
      mutable PipeKva: KPtr
      mutable PipePaddr: PAddr
      mutable SlotCount: int
      mutable SlotCapacity: int
      mutable PowerboxToken: int64
      mutable Assembler: UvcZeroCopyAssembler option }

type private MicSession =
    { mutable Live: bool
      mutable Revoked: bool
      mutable GrantId: int64
      mutable Generation: int64
      mutable HolderPid: int
      mutable DeviceId: int
      mutable Format: int
      mutable SampleRate: int
      mutable Channels: int
      mutable PipeKva: KPtr
      mutable PipePaddr: PAddr
      mutable RingBytes: int
      mutable PeriodBytes: int
      mutable PowerboxToken: int64
      mutable HdaStream: HdaInputStream option }

type BrokerState =
    private
        { AuthoritySecret: int64
          Cameras: CameraSession[]
          Mics: MicSession[]
          mutable NextGrantId: int64
          mutable GlobalGeneration: int64
          mutable ActiveCameras: int
          mutable ActiveMics: int }

let private emptyCameraSession () : CameraSession =
    { Live = false; Revoked = false; GrantId = 0L; Generation = 0L; HolderPid = 0
      DeviceId = 0; Format = VIDEO_FMT_UNKNOWN; Width = 0; Height = 0; Fps = 0
      PipeKva = kptrNull; PipePaddr = paddrOf 0L; SlotCount = 0; SlotCapacity = 0
      PowerboxToken = 0L; Assembler = None }

let private emptyMicSession () : MicSession =
    { Live = false; Revoked = false; GrantId = 0L; Generation = 0L; HolderPid = 0
      DeviceId = 0; Format = AUDIO_FMT_UNKNOWN; SampleRate = 0; Channels = 0
      PipeKva = kptrNull; PipePaddr = paddrOf 0L; RingBytes = 0; PeriodBytes = 0
      PowerboxToken = 0L; HdaStream = None }

// Compositor-bound default indicator view for OsPanel / Prism top bar.
type private MediaPanelBinding =
    { mutable Bound: BrokerState option }

let private panelBinding : MediaPanelBinding = { Bound = None }

let createBroker (authoritySeed: int64) (bindPanel: bool) : struct (BrokerState * MediaPowerboxAuthority) =
    let secret = if authoritySeed = 0L then 0x4D4544494131L else authoritySeed ^^^ 0x6C8E9CF570932BD5L
    let broker =
        { AuthoritySecret = secret
          Cameras = Array.init MAX_CAMERA_GRANTS (fun _ -> emptyCameraSession ())
          Mics = Array.init MAX_MIC_GRANTS (fun _ -> emptyMicSession ())
          NextGrantId = 1L
          GlobalGeneration = 1L
          ActiveCameras = 0
          ActiveMics = 0 }
    let auth = { AuthoritySecret = secret; IssuerId = 1 }
    if bindPanel then panelBinding.Bound <- Some broker
    struct (broker, auth)

let private authorityValid (b: BrokerState) (auth: MediaPowerboxAuthority) : bool =
    auth.AuthoritySecret = b.AuthoritySecret && auth.IssuerId > 0

let private computeMediaToken (secret: int64) (kindTag: int64) (grantId: int64) (gen: int64) (holderPid: int) (devId: int) : int64 =
    let m = secret ^^^ (kindTag <<< 48) ^^^ (grantId * 0x9E3779B97F4A7C15L) ^^^ (gen * 0xBF58476D1CE4E5B9L)
    m ^^^ (int64 holderPid <<< 16) ^^^ (int64 devId * 0x94D049BB133111EBL)

let private recomputeIndicators (b: BrokerState) : unit =
    let mutable cams = 0
    for i = 0 to b.Cameras.Length - 1 do
        if b.Cameras.[i].Live && not b.Cameras.[i].Revoked then cams <- cams + 1
    let mutable mics = 0
    for i = 0 to b.Mics.Length - 1 do
        if b.Mics.[i].Live && not b.Mics.[i].Revoked then mics <- mics + 1
    b.ActiveCameras <- cams
    b.ActiveMics <- mics

// ---- Ambient capture is ALWAYS denied --------------------------------------

let requestAmbientCamera (_b: BrokerState) (_holderPid: int) (_deviceId: int) : MediaResult<CameraGrant> =
    MediaErr MediaDeniedAmbient

let requestAmbientMic (_b: BrokerState) (_holderPid: int) (_deviceId: int) : MediaResult<MicGrant> =
    MediaErr MediaDeniedAmbient

// ---- Camera/1 Powerbox grant, zero-copy UVC ingest, consume, revoke --------

let mintCameraGrant
    (b: BrokerState)
    (auth: MediaPowerboxAuthority)
    (holderPid: int)
    (deviceId: int)
    (format: int)
    (width: int)
    (height: int)
    (fps: int)
    (pipeKva: KPtr)
    (pipePaddr: PAddr)
    (slotCount: int)
    (slotCapacity: int)
    : MediaResult<CameraGrant> =
    if not (authorityValid b auth) then MediaErr MediaDeniedAmbient
    elif holderPid <= 0 || deviceId < 0 || fps <= 0 || not (videoFormatValid format) || width <= 0 || height <= 0 then
        MediaErr MediaInvalidFormat
    elif kIsNull pipeKva || int64 pipePaddr = 0L then
        MediaErr MediaBadGrant
    else
        let mutable freeIdx = -1
        let mutable busy = false
        for i = 0 to b.Cameras.Length - 1 do
            let s = b.Cameras.[i]
            if s.Live && not s.Revoked && s.DeviceId = deviceId then busy <- true
            if not s.Live && freeIdx < 0 then freeIdx <- i
        if busy then MediaErr MediaDeviceBusy
        elif freeIdx < 0 then MediaErr MediaRingFull
        else
            let gid = b.NextGrantId
            let gen = b.GlobalGeneration
            if not (cameraPipeInit pipeKva slotCount slotCapacity format width height gen) then
                MediaErr MediaBadGrant
            else
                b.NextGrantId <- gid + 1L
                let tok = computeMediaToken b.AuthoritySecret 1L gid gen holderPid deviceId
                let alignedCap = cameraPipeAlignedSlotCapacity slotCapacity
                let target : UvcRingTarget =
                    { AcquireSlot = fun () -> cameraPipeAcquireWriteSlot pipeKva pipePaddr gen
                      CommitSlot = fun idx len seq pts scr -> cameraPipeCommitSlot pipeKva pipePaddr gen idx len seq pts scr }
                let assembler = createZeroCopyAssembler target alignedCap
                let s = b.Cameras.[freeIdx]
                s.Live <- true
                s.Revoked <- false
                s.GrantId <- gid
                s.Generation <- gen
                s.HolderPid <- holderPid
                s.DeviceId <- deviceId
                s.Format <- format
                s.Width <- width
                s.Height <- height
                s.Fps <- fps
                s.PipeKva <- pipeKva
                s.PipePaddr <- pipePaddr
                s.SlotCount <- slotCount
                s.SlotCapacity <- alignedCap
                s.PowerboxToken <- tok
                s.Assembler <- Some assembler
                recomputeIndicators b
                MediaOk
                    { GrantId = gid
                      Generation = gen
                      HolderPid = holderPid
                      DeviceId = deviceId
                      Format = format
                      Width = width
                      Height = height
                      Fps = fps
                      PipeKva = pipeKva
                      PipePaddr = pipePaddr
                      SlotCount = slotCount
                      SlotCapacity = alignedCap
                      PowerboxToken = tok }

let private findCameraSession (b: BrokerState) (grantId: int64) : int =
    let mutable found = -1
    let mutable i = 0
    while i < b.Cameras.Length && found < 0 do
        if b.Cameras.[i].GrantId = grantId then found <- i
        i <- i + 1
    found

/// Feed a USB UVC payload packet straight into the camera grant's shared Rbt.Pipe
/// ring slot (0 intermediate copies). Returns true if a full frame completed.
let ingestCameraPacket (b: BrokerState) (grantId: int64) (pktKva: KPtr) (pktLen: int) : bool =
    let idx = findCameraSession b grantId
    if idx < 0 then false
    else
        let s = b.Cameras.[idx]
        if not s.Live || s.Revoked then false
        else
            match s.Assembler with
            | Some asm -> ingestPacket asm pktKva pktLen
            | None -> false

let cameraAssemblerStats (b: BrokerState) (grantId: int64) : struct (int64 * int64 * int64) =
    let idx = findCameraSession b grantId
    if idx < 0 then struct (0L, 0L, 0L)
    else
        match b.Cameras.[idx].Assembler with
        | Some asm -> struct (asm.CompletedFrames, asm.DroppedErrorFrames, asm.IntermediateCopyCount)
        | None -> struct (0L, 0L, 0L)

let consumeCameraFrame (b: BrokerState) (grant: CameraGrant) : MediaResult<CameraFrameSlot> =
    let expectedTok = computeMediaToken b.AuthoritySecret 1L grant.GrantId grant.Generation grant.HolderPid grant.DeviceId
    if grant.GrantId <= 0L || grant.PowerboxToken = 0L || grant.PowerboxToken <> expectedTok then
        MediaErr MediaBadGrant
    else
        let idx = findCameraSession b grant.GrantId
        if idx < 0 then MediaErr MediaRevoked
        else
            let s = b.Cameras.[idx]
            if not s.Live || s.Revoked || s.Generation <> grant.Generation ||
               s.PowerboxToken <> grant.PowerboxToken || s.HolderPid <> grant.HolderPid then
                MediaErr MediaRevoked
            else
                cameraPipeTryConsume s.PipeKva s.Generation

/// Instant fail-closed camera revocation: stops stream, bumps generation,
/// zeroizes ALL shared CameraPipe descriptors + payload pages, clears indicator.
let revokeCamera (b: BrokerState) (auth: MediaPowerboxAuthority) (grantId: int64) : bool =
    if not (authorityValid b auth) || grantId <= 0L then false
    else
        let idx = findCameraSession b grantId
        if idx < 0 then false
        else
            let s = b.Cameras.[idx]
            if not s.Live || s.Revoked then false
            else
                b.GlobalGeneration <- b.GlobalGeneration + 1L
                s.Revoked <- true
                s.Live <- false
                s.PowerboxToken <- 0L
                s.Assembler <- None
                cameraPipeRevokeAndZeroize s.PipeKva b.GlobalGeneration
                recomputeIndicators b
                true

// ---- Mic/1 Powerbox grant, zero-copy HDA ISD DMA capture, consume, revoke --

let mintMicGrant
    (b: BrokerState)
    (auth: MediaPowerboxAuthority)
    (holderPid: int)
    (deviceId: int)
    (format: int)
    (hdaBar: MmioBase)
    (streamIdx: int)
    (streamTag: int)
    (bdlKva: KPtr)
    (bdlPaddr: PAddr)
    (pipeKva: KPtr)
    (pipePaddr: PAddr)
    (bdlEntries: int)
    (periodBytes: int)
    : MediaResult<MicGrant> =
    if not (authorityValid b auth) then MediaErr MediaDeniedAmbient
    elif holderPid <= 0 || deviceId < 0 || not (audioFormatValid format) then MediaErr MediaInvalidFormat
    elif kIsNull bdlKva || int64 bdlPaddr = 0L || kIsNull pipeKva || int64 pipePaddr = 0L then MediaErr MediaBadGrant
    else
        let mutable freeIdx = -1
        let mutable busy = false
        for i = 0 to b.Mics.Length - 1 do
            let s = b.Mics.[i]
            if s.Live && not s.Revoked && s.DeviceId = deviceId then busy <- true
            if not s.Live && freeIdx < 0 then freeIdx <- i
        if busy then MediaErr MediaDeviceBusy
        elif freeIdx < 0 then MediaErr MediaRingFull
        else
            let ringBytes = bdlEntries * periodBytes
            let gid = b.NextGrantId
            let gen = b.GlobalGeneration
            if not (micPipeInit pipeKva ringBytes periodBytes format AUDIO_SAMPLE_RATE_48K AUDIO_CHANNELS_STEREO gen) then
                MediaErr MediaBadGrant
            else
                let dataKva = micPipeDataKva pipeKva
                let dataPaddr = micPipeDataPaddr pipePaddr
                let cfg : HdaCaptureConfig =
                    { StreamIdx = streamIdx
                      StreamTag = streamTag
                      BdlEntries = bdlEntries
                      PeriodBytes = periodBytes
                      FmtWord = hdaFormatWord format }
                match configureAndStart hdaBar cfg bdlKva bdlPaddr dataKva dataPaddr with
                | None ->
                    micPipeRevokeAndZeroize pipeKva (gen + 1L)
                    MediaErr MediaDeviceGone
                | Some stream ->
                    b.NextGrantId <- gid + 1L
                    let tok = computeMediaToken b.AuthoritySecret 2L gid gen holderPid deviceId
                    let s = b.Mics.[freeIdx]
                    s.Live <- true
                    s.Revoked <- false
                    s.GrantId <- gid
                    s.Generation <- gen
                    s.HolderPid <- holderPid
                    s.DeviceId <- deviceId
                    s.Format <- format
                    s.SampleRate <- AUDIO_SAMPLE_RATE_48K
                    s.Channels <- AUDIO_CHANNELS_STEREO
                    s.PipeKva <- pipeKva
                    s.PipePaddr <- pipePaddr
                    s.RingBytes <- ringBytes
                    s.PeriodBytes <- periodBytes
                    s.PowerboxToken <- tok
                    s.HdaStream <- Some stream
                    recomputeIndicators b
                    MediaOk
                        { GrantId = gid
                          Generation = gen
                          HolderPid = holderPid
                          DeviceId = deviceId
                          Format = format
                          SampleRate = AUDIO_SAMPLE_RATE_48K
                          Channels = AUDIO_CHANNELS_STEREO
                          PipeKva = pipeKva
                          PipePaddr = pipePaddr
                          RingBytes = ringBytes
                          PeriodBytes = periodBytes
                          PowerboxToken = tok }

let private findMicSession (b: BrokerState) (grantId: int64) : int =
    let mutable found = -1
    let mutable i = 0
    while i < b.Mics.Length && found < 0 do
        if b.Mics.[i].GrantId = grantId then found <- i
        i <- i + 1
    found

/// Poll HDA SD_LPIB and advance MicPipe WritePos directly (0 PCM copies!).
let pollMicCapture (b: BrokerState) (grantId: int64) : int =
    let idx = findMicSession b grantId
    if idx < 0 then 0
    else
        let s = b.Mics.[idx]
        if not s.Live || s.Revoked then 0
        else
            match s.HdaStream with
            | None -> 0
            | Some stream ->
                let delta = pollLpib stream
                if delta > 0 then
                    micPipeAdvanceWrite s.PipeKva s.Generation delta |> ignore
                delta

let micStreamStats (b: BrokerState) (grantId: int64) : struct (int64 * int64 * int64) =
    let idx = findMicSession b grantId
    if idx < 0 then struct (0L, 0L, 0L)
    else
        match b.Mics.[idx].HdaStream with
        | Some st -> struct (st.TotalCapturedBytes, st.WrapCount, st.PcmCopyCount)
        | None -> struct (0L, 0L, 0L)

let peekMicAudio (b: BrokerState) (grant: MicGrant) : MediaResult<MicAudioSlice> =
    let expectedTok = computeMediaToken b.AuthoritySecret 2L grant.GrantId grant.Generation grant.HolderPid grant.DeviceId
    if grant.GrantId <= 0L || grant.PowerboxToken = 0L || grant.PowerboxToken <> expectedTok then
        MediaErr MediaBadGrant
    else
        let idx = findMicSession b grant.GrantId
        if idx < 0 then MediaErr MediaRevoked
        else
            let s = b.Mics.[idx]
            if not s.Live || s.Revoked || s.Generation <> grant.Generation ||
               s.PowerboxToken <> grant.PowerboxToken || s.HolderPid <> grant.HolderPid then
                MediaErr MediaRevoked
            else
                micPipePeekSlice s.PipeKva s.PipePaddr s.Generation

let advanceMicRead (b: BrokerState) (grant: MicGrant) (consumedBytes: int) : MediaResult<int64> =
    let expectedTok = computeMediaToken b.AuthoritySecret 2L grant.GrantId grant.Generation grant.HolderPid grant.DeviceId
    if grant.GrantId <= 0L || grant.PowerboxToken = 0L || grant.PowerboxToken <> expectedTok then
        MediaErr MediaBadGrant
    else
        let idx = findMicSession b grant.GrantId
        if idx < 0 then MediaErr MediaRevoked
        else
            let s = b.Mics.[idx]
            if not s.Live || s.Revoked || s.Generation <> grant.Generation ||
               s.PowerboxToken <> grant.PowerboxToken || s.HolderPid <> grant.HolderPid then
                MediaErr MediaRevoked
            else
                micPipeAdvanceRead s.PipeKva s.Generation consumedBytes

/// Instant fail-closed mic revocation: stops HDA ISD DMA, zeroizes BDL & PCM
/// ring pages, bumps generation, clears indicator, rejects all subsequent reads.
let revokeMic (b: BrokerState) (auth: MediaPowerboxAuthority) (grantId: int64) : bool =
    if not (authorityValid b auth) || grantId <= 0L then false
    else
        let idx = findMicSession b grantId
        if idx < 0 then false
        else
            let s = b.Mics.[idx]
            if not s.Live || s.Revoked then false
            else
                b.GlobalGeneration <- b.GlobalGeneration + 1L
                s.Revoked <- true
                s.Live <- false
                s.PowerboxToken <- 0L
                match s.HdaStream with
                | Some stream -> stopAndZeroize stream
                | None -> ()
                s.HdaStream <- None
                micPipeRevokeAndZeroize s.PipeKva b.GlobalGeneration
                recomputeIndicators b
                true

// ---- Unspoofable camera & mic indicator state ------------------------------

let isCameraActiveIn (b: BrokerState) : bool = b.ActiveCameras > 0
let isMicActiveIn (b: BrokerState) : bool = b.ActiveMics > 0

let activeMediaSummaryIn (b: BrokerState) : MediaIndicatorState =
    let camOn = b.ActiveCameras > 0
    let micOn = b.ActiveMics > 0
    let label =
        if camOn && micOn then "CAM+MIC"
        elif camOn then "CAM"
        elif micOn then "MIC"
        else ""
    { CameraActive = camOn
      CameraGrants = b.ActiveCameras
      MicActive = micOn
      MicGrants = b.ActiveMics
      Label = label }

/// Direct read-only camera privacy indicator for OsPanel / Prism top bar.
let isCameraActive () : bool =
    match panelBinding.Bound with
    | Some b -> isCameraActiveIn b
    | None -> false

/// Direct read-only mic privacy indicator for OsPanel / Prism top bar.
let isMicActive () : bool =
    match panelBinding.Bound with
    | Some b -> isMicActiveIn b
    | None -> false

/// Direct read-only camera+mic privacy summary for OsPanel / Prism top bar.
let activeMediaSummary () : MediaIndicatorState =
    match panelBinding.Bound with
    | Some b -> activeMediaSummaryIn b
    | None -> { CameraActive = false; CameraGrants = 0; MicActive = false; MicGrants = 0; Label = "" }
