/// Camera/1 & Mic/1 wire protocol, typed Powerbox grants, zero-copy Rbt.Pipe
/// shared rings, and unspoofable camera/mic active indicator types.
module MediaCaptureWire

// ---- Camera/1 video formats ------------------------------------------------

[<Literal>]
let VIDEO_FMT_UNKNOWN = 0
[<Literal>]
let VIDEO_FMT_NV12 = 1
[<Literal>]
let VIDEO_FMT_YUY2 = 2
[<Literal>]
let VIDEO_FMT_MJPEG = 3
[<Literal>]
let VIDEO_FMT_XRGB8888 = 4

[<Literal>]
let FOURCC_NV12 = 0x3231564E
[<Literal>]
let FOURCC_YUY2 = 0x32595559
[<Literal>]
let FOURCC_YUYV = 0x56595559
[<Literal>]
let FOURCC_MJPEG = 0x47504A4D
[<Literal>]
let FOURCC_XRGB = 0x34325258

let videoFormatFourcc (fmt: int) : int =
    match fmt with
    | VIDEO_FMT_NV12 -> FOURCC_NV12
    | VIDEO_FMT_YUY2 -> FOURCC_YUY2
    | VIDEO_FMT_MJPEG -> FOURCC_MJPEG
    | VIDEO_FMT_XRGB8888 -> FOURCC_XRGB
    | _ -> 0

let videoFormatFromFourcc (fourcc: int) : int =
    if fourcc = FOURCC_NV12 then VIDEO_FMT_NV12
    elif fourcc = FOURCC_YUY2 || fourcc = FOURCC_YUYV then VIDEO_FMT_YUY2
    elif fourcc = FOURCC_MJPEG then VIDEO_FMT_MJPEG
    elif fourcc = FOURCC_XRGB then VIDEO_FMT_XRGB8888
    else VIDEO_FMT_UNKNOWN

let videoFormatValid (fmt: int) : bool =
    fmt = VIDEO_FMT_NV12 || fmt = VIDEO_FMT_YUY2 || fmt = VIDEO_FMT_MJPEG || fmt = VIDEO_FMT_XRGB8888

let videoFrameBytes (fmt: int) (width: int) (height: int) : int =
    if width <= 0 || height <= 0 then 0
    else
        match fmt with
        | VIDEO_FMT_NV12 -> width * height * 3 / 2
        | VIDEO_FMT_YUY2 -> width * height * 2
        | VIDEO_FMT_XRGB8888 -> width * height * 4
        | VIDEO_FMT_MJPEG -> width * height * 2
        | _ -> 0

// ---- Mic/1 audio formats ---------------------------------------------------

[<Literal>]
let AUDIO_FMT_UNKNOWN = 0
[<Literal>]
let AUDIO_FMT_PCM16_STEREO_48K = 1
[<Literal>]
let AUDIO_FMT_F32_STEREO_48K = 2

[<Literal>]
let AUDIO_SAMPLE_RATE_48K = 48000
[<Literal>]
let AUDIO_CHANNELS_STEREO = 2

let audioFormatValid (fmt: int) : bool =
    fmt = AUDIO_FMT_PCM16_STEREO_48K || fmt = AUDIO_FMT_F32_STEREO_48K

let audioBytesPerFrame (fmt: int) : int =
    match fmt with
    | AUDIO_FMT_PCM16_STEREO_48K -> 4   // 2 ch * 2 bytes (S16_LE)
    | AUDIO_FMT_F32_STEREO_48K -> 8     // 2 ch * 4 bytes (F32_LE)
    | _ -> 0

/// Intel HDA SDnFMT register word (HDA 1.0a §3.7.1):
///   48 kHz base (0), mult 1 (0), div 1 (0), 2 channels (1):
///   16-bit (BITS=001) => 0x0011; 32-bit (BITS=100) => 0x0041.
let hdaFormatWord (fmt: int) : int =
    match fmt with
    | AUDIO_FMT_PCM16_STEREO_48K -> 0x0011
    | AUDIO_FMT_F32_STEREO_48K -> 0x0041
    | _ -> 0

// ---- Capability errors & typed results -------------------------------------

type MediaCapError =
    | MediaDeniedAmbient
    | MediaRevoked
    | MediaInvalidFormat
    | MediaDeviceBusy
    | MediaDeviceGone
    | MediaRingEmpty
    | MediaRingFull
    | MediaBadGrant

type MediaResult<'T> =
    | MediaOk of 'T
    | MediaErr of MediaCapError

// ---- Powerbox capability grants --------------------------------------------

type CameraGrant =
    { GrantId: int64
      Generation: int64
      HolderPid: int
      DeviceId: int
      Format: int
      Width: int
      Height: int
      Fps: int
      PipeKva: KPtr
      PipePaddr: PAddr
      SlotCount: int
      SlotCapacity: int
      PowerboxToken: int64 }

type MicGrant =
    { GrantId: int64
      Generation: int64
      HolderPid: int
      DeviceId: int
      Format: int
      SampleRate: int
      Channels: int
      PipeKva: KPtr
      PipePaddr: PAddr
      RingBytes: int
      PeriodBytes: int
      PowerboxToken: int64 }

type CameraFrameSlot =
    { SlotIdx: int
      PayloadBytes: int
      Width: int
      Height: int
      Format: int
      Seq: int64
      Pts: int64
      Scr: int64
      DataPaddr: PAddr
      DataKva: KPtr }

type MicAudioSlice =
    { OffsetBytes: int
      LengthBytes: int
      ReadPos: int64
      WritePos: int64
      DataPaddr: PAddr
      DataKva: KPtr }

/// Read-only unspoofable camera/mic privacy indicator state for OsPanel / Prism.
type MediaIndicatorState =
    { CameraActive: bool
      CameraGrants: int
      MicActive: bool
      MicGrants: int
      Label: string }

// ---- Zero-copy Camera/1 Rbt.Pipe SPSC ring ---------------------------------
// Layout at PipeKva:
//   Header (64 bytes):
//     +0  : Magic (0x43414D31 "CAM1")
//     +4  : SlotCount (power of 2, 2..32)
//     +8  : SlotCapacity (page-aligned bytes per slot)
//     +12 : Revoked (0 = active, 1 = revoked)
//     +16 : WriteIdx (i64)
//     +24 : ReadIdx (i64)
//     +32 : Generation (i64)
//     +40 : DroppedFrames (i64)
//     +48 : PayloadBaseOffset (i32, page-aligned)
//     +52 : Format (i32)
//     +56 : Width (i32)
//     +60 : Height (i32)
//   Slot descriptors: +64 .. +(64 + SlotCount * 64)
//     each 64 bytes:
//       +0  : SlotIdx (i32)
//       +4  : PayloadBytes (i32)
//       +8  : Width (i32)
//       +12 : Height (i32)
//       +16 : Format (i32)
//       +20 : Flags (i32)
//       +24 : Seq (i64)
//       +32 : Pts (i64)
//       +40 : Scr (i64)
//       +48 : DataOffset (i64)
//       +56 : DataPaddr (i64)
//   Payload pages: starting at PayloadBaseOffset (4096-byte aligned),
//     slot i payload is at PayloadBaseOffset + i * SlotCapacity.
//     USB UVC writes video payloads directly into this slot (0 intermediate copies).

[<Literal>]
let CAM_PIPE_MAGIC = 0x43414D31
[<Literal>]
let CAM_PIPE_HEADER_BYTES = 64
[<Literal>]
let CAM_PIPE_SLOT_DESC_BYTES = 64

let private alignUp4096 (n: int) : int = (n + 4095) &&& ~~~4095
let private isCamSlotCountOk (n: int) : bool = n >= 2 && n <= 32 && (n &&& (n - 1)) = 0

let cameraPipePayloadBaseOffset (slotCount: int) : int =
    alignUp4096 (CAM_PIPE_HEADER_BYTES + slotCount * CAM_PIPE_SLOT_DESC_BYTES)

let cameraPipeAlignedSlotCapacity (slotCapacity: int) : int =
    if slotCapacity <= 0 then 0 else alignUp4096 slotCapacity

let cameraPipeTotalBytes (slotCount: int) (slotCapacity: int) : int =
    cameraPipePayloadBaseOffset slotCount + slotCount * cameraPipeAlignedSlotCapacity slotCapacity

let cameraPipeInit
    (pipeKva: KPtr)
    (slotCount: int)
    (slotCapacity: int)
    (format: int)
    (width: int)
    (height: int)
    (generation: int64)
    : bool =
    let alignedCap = cameraPipeAlignedSlotCapacity slotCapacity
    if kIsNull pipeKva || not (isCamSlotCountOk slotCount) || alignedCap <= 0 ||
       not (videoFormatValid format) || width <= 0 || height <= 0 || generation <= 0L then false
    else
        let baseOff = cameraPipePayloadBaseOffset slotCount
        let total = baseOff + slotCount * alignedCap
        kZero pipeKva (total * 1<bytes>)
        kWr32 pipeKva 0<bytes> CAM_PIPE_MAGIC
        kWr32 pipeKva 4<bytes> slotCount
        kWr32 pipeKva 8<bytes> alignedCap
        kWr32 pipeKva 12<bytes> 0
        kWr64 pipeKva 16<bytes> 0L
        kWr64 pipeKva 24<bytes> 0L
        kWr64 pipeKva 32<bytes> generation
        kWr64 pipeKva 40<bytes> 0L
        kWr32 pipeKva 48<bytes> baseOff
        kWr32 pipeKva 52<bytes> format
        kWr32 pipeKva 56<bytes> width
        kWr32 pipeKva 60<bytes> height
        dmaWmb ()
        true

let cameraPipeIsRevoked (pipeKva: KPtr) (expectedGen: int64) : bool =
    if kIsNull pipeKva then true
    else
        kRd32 pipeKva 0<bytes> <> CAM_PIPE_MAGIC ||
        kRd32 pipeKva 12<bytes> <> 0 ||
        kRd64 pipeKva 32<bytes> <> expectedGen

/// Direct KPtr/PAddr of the current write slot payload buffer (0 copies for UVC producer).
let cameraPipeAcquireWriteSlot (pipeKva: KPtr) (pipePaddr: PAddr) (expectedGen: int64) : struct (int * KPtr * PAddr * int) =
    if cameraPipeIsRevoked pipeKva expectedGen then struct (-1, kptrNull, paddrOf 0L, 0)
    else
        let slotCount = kRd32 pipeKva 4<bytes>
        let slotCap = kRd32 pipeKva 8<bytes>
        let baseOff = kRd32 pipeKva 48<bytes>
        let w = kRd64 pipeKva 16<bytes>
        let r = kRd64 pipeKva 24<bytes>
        if w - r >= int64 slotCount then
            let dropped = kRd64 pipeKva 40<bytes>
            kWr64 pipeKva 40<bytes> (dropped + 1L)
            struct (-1, kptrNull, paddrOf 0L, 0)
        else
            let idx = int (w &&& int64 (slotCount - 1))
            let dataOff = int64 baseOff + int64 idx * int64 slotCap
            let dstKva = kAddL pipeKva (dataOff * 1L<bytes>)
            let dstPaddr = paddrOf (int64 pipePaddr + dataOff)
            struct (idx, dstKva, dstPaddr, slotCap)

/// Commit a completed video frame already assembled in-place inside slotIdx.
let cameraPipeCommitSlot
    (pipeKva: KPtr)
    (pipePaddr: PAddr)
    (expectedGen: int64)
    (slotIdx: int)
    (payloadBytes: int)
    (seq: int64)
    (pts: int64)
    (scr: int64)
    : bool =
    if cameraPipeIsRevoked pipeKva expectedGen || slotIdx < 0 then false
    else
        let slotCount = kRd32 pipeKva 4<bytes>
        let slotCap = kRd32 pipeKva 8<bytes>
        let baseOff = kRd32 pipeKva 48<bytes>
        let w = kRd64 pipeKva 16<bytes>
        let r = kRd64 pipeKva 24<bytes>
        let expectedIdx = int (w &&& int64 (slotCount - 1))
        if slotIdx <> expectedIdx || w - r >= int64 slotCount || payloadBytes <= 0 || payloadBytes > slotCap then
            false
        else
            let descPtr = kAdd pipeKva ((CAM_PIPE_HEADER_BYTES + slotIdx * CAM_PIPE_SLOT_DESC_BYTES) * 1<bytes>)
            let dataOff = int64 baseOff + int64 slotIdx * int64 slotCap
            let dataPaddr = int64 pipePaddr + dataOff
            kWr32 descPtr 0<bytes> slotIdx
            kWr32 descPtr 4<bytes> payloadBytes
            kWr32 descPtr 8<bytes> (kRd32 pipeKva 56<bytes>)
            kWr32 descPtr 12<bytes> (kRd32 pipeKva 60<bytes>)
            kWr32 descPtr 16<bytes> (kRd32 pipeKva 52<bytes>)
            kWr32 descPtr 20<bytes> 1
            kWr64 descPtr 24<bytes> seq
            kWr64 descPtr 32<bytes> pts
            kWr64 descPtr 40<bytes> scr
            kWr64 descPtr 48<bytes> dataOff
            kWr64 descPtr 56<bytes> dataPaddr
            dmaWmb ()
            kWr64 pipeKva 16<bytes> (w + 1L)
            true

/// Ring-3 consumer pops next completed video frame zero-copy directly from shared ring.
let cameraPipeTryConsume (pipeKva: KPtr) (expectedGen: int64) : MediaResult<CameraFrameSlot> =
    if cameraPipeIsRevoked pipeKva expectedGen then MediaErr MediaRevoked
    else
        dmaRmb ()
        let slotCount = kRd32 pipeKva 4<bytes>
        let w = kRd64 pipeKva 16<bytes>
        let r = kRd64 pipeKva 24<bytes>
        if r >= w then MediaErr MediaRingEmpty
        else
            let idx = int (r &&& int64 (slotCount - 1))
            let descPtr = kAdd pipeKva ((CAM_PIPE_HEADER_BYTES + idx * CAM_PIPE_SLOT_DESC_BYTES) * 1<bytes>)
            let dataOff = kRd64 descPtr 48<bytes>
            let slot =
                { SlotIdx = kRd32 descPtr 0<bytes>
                  PayloadBytes = kRd32 descPtr 4<bytes>
                  Width = kRd32 descPtr 8<bytes>
                  Height = kRd32 descPtr 12<bytes>
                  Format = kRd32 descPtr 16<bytes>
                  Seq = kRd64 descPtr 24<bytes>
                  Pts = kRd64 descPtr 32<bytes>
                  Scr = kRd64 descPtr 40<bytes>
                  DataPaddr = paddrOf (kRd64 descPtr 56<bytes>)
                  DataKva = kAddL pipeKva (dataOff * 1L<bytes>) }
            dmaWmb ()
            kWr64 pipeKva 24<bytes> (r + 1L)
            MediaOk slot

/// Instant fail-closed revocation: bumps generation, marks revoked, and
/// zeroizes ALL slot descriptors and ALL shared video frame payload pages.
let cameraPipeRevokeAndZeroize (pipeKva: KPtr) (newGeneration: int64) : unit =
    if not (kIsNull pipeKva) && kRd32 pipeKva 0<bytes> = CAM_PIPE_MAGIC then
        let slotCount = kRd32 pipeKva 4<bytes>
        let slotCap = kRd32 pipeKva 8<bytes>
        let baseOff = kRd32 pipeKva 48<bytes>
        kWr32 pipeKva 12<bytes> 1
        kWr64 pipeKva 32<bytes> newGeneration
        if isCamSlotCountOk slotCount && slotCap > 0 && baseOff >= CAM_PIPE_HEADER_BYTES then
            let clearBytes = (baseOff - CAM_PIPE_HEADER_BYTES) + slotCount * slotCap
            kZero (kAdd pipeKva (CAM_PIPE_HEADER_BYTES * 1<bytes>)) (clearBytes * 1<bytes>)
        dmaWmb ()

// ---- Zero-copy Mic/1 Rbt.Pipe PCM SPSC ring --------------------------------
// Layout at PipeKva:
//   Page 0 (4096 bytes): Control header
//     +0  : Magic (0x4D494331 "MIC1")
//     +4  : RingBytes (multiple of PeriodBytes & 128-byte aligned)
//     +8  : PeriodBytes (multiple of 128, typically 4096)
//     +12 : Revoked (0 = active, 1 = revoked)
//     +16 : WritePos (i64, monotonic bytes DMA'd by HDA SD_LPIB)
//     +24 : ReadPos (i64, monotonic bytes consumed by Ring-3)
//     +32 : Generation (i64)
//     +40 : Overruns (i64)
//     +48 : SampleRate (i32)
//     +52 : Channels (i32)
//     +56 : Format (i32)
//     +60 : DataOffset (i32 = 4096)
//   Pages 1..N (starting at +4096): DMA PCM Ring Buffer
//     HDA ISD BDL entries point DIRECTLY at PipePaddr + 4096 + i * PeriodBytes.
//     Zero PCM copies from hardware DMA to Ring-3 consumer!

[<Literal>]
let MIC_PIPE_MAGIC = 0x4D494331
[<Literal>]
let MIC_PIPE_DATA_OFFSET = 4096

let micPipeTotalBytes (ringBytes: int) : int =
    MIC_PIPE_DATA_OFFSET + ringBytes

let micPipeDataKva (pipeKva: KPtr) : KPtr =
    kAdd pipeKva (MIC_PIPE_DATA_OFFSET * 1<bytes>)

let micPipeDataPaddr (pipePaddr: PAddr) : PAddr =
    paddrOf (int64 pipePaddr + int64 MIC_PIPE_DATA_OFFSET)

let micPipeInit
    (pipeKva: KPtr)
    (ringBytes: int)
    (periodBytes: int)
    (format: int)
    (sampleRate: int)
    (channels: int)
    (generation: int64)
    : bool =
    if kIsNull pipeKva || ringBytes <= 0 || periodBytes <= 0 ||
       (ringBytes &&& 127) <> 0 || (periodBytes &&& 127) <> 0 ||
       ringBytes % periodBytes <> 0 || (ringBytes / periodBytes) < 2 ||
       not (audioFormatValid format) || sampleRate <= 0 || channels <= 0 || generation <= 0L then false
    else
        kZero pipeKva ((MIC_PIPE_DATA_OFFSET + ringBytes) * 1<bytes>)
        kWr32 pipeKva 0<bytes> MIC_PIPE_MAGIC
        kWr32 pipeKva 4<bytes> ringBytes
        kWr32 pipeKva 8<bytes> periodBytes
        kWr32 pipeKva 12<bytes> 0
        kWr64 pipeKva 16<bytes> 0L
        kWr64 pipeKva 24<bytes> 0L
        kWr64 pipeKva 32<bytes> generation
        kWr64 pipeKva 40<bytes> 0L
        kWr32 pipeKva 48<bytes> sampleRate
        kWr32 pipeKva 52<bytes> channels
        kWr32 pipeKva 56<bytes> format
        kWr32 pipeKva 60<bytes> MIC_PIPE_DATA_OFFSET
        dmaWmb ()
        true

let micPipeIsRevoked (pipeKva: KPtr) (expectedGen: int64) : bool =
    if kIsNull pipeKva then true
    else
        kRd32 pipeKva 0<bytes> <> MIC_PIPE_MAGIC ||
        kRd32 pipeKva 12<bytes> <> 0 ||
        kRd64 pipeKva 32<bytes> <> expectedGen

/// Advance WritePos by newly DMA'd byte count reported by HDA SD_LPIB (0 copies!).
let micPipeAdvanceWrite (pipeKva: KPtr) (expectedGen: int64) (deltaBytes: int) : bool =
    if micPipeIsRevoked pipeKva expectedGen || deltaBytes < 0 then false
    elif deltaBytes = 0 then true
    else
        let ringBytes = int64 (kRd32 pipeKva 4<bytes>)
        let w = kRd64 pipeKva 16<bytes> + int64 deltaBytes
        let r = kRd64 pipeKva 24<bytes>
        if w - r > ringBytes then
            let overruns = kRd64 pipeKva 40<bytes>
            kWr64 pipeKva 40<bytes> (overruns + 1L)
            // Keep unread window bounded to the ring size so consumer stays in sync.
            kWr64 pipeKva 24<bytes> (w - ringBytes)
        dmaWmb ()
        kWr64 pipeKva 16<bytes> w
        true

let micPipeAvailableBytes (pipeKva: KPtr) (expectedGen: int64) : int =
    if micPipeIsRevoked pipeKva expectedGen then 0
    else
        dmaRmb ()
        let w = kRd64 pipeKva 16<bytes>
        let r = kRd64 pipeKva 24<bytes>
        if w <= r then 0 else int (w - r)

/// Return the next contiguous zero-copy readable slice directly inside the DMA PCM ring.
let micPipePeekSlice (pipeKva: KPtr) (pipePaddr: PAddr) (expectedGen: int64) : MediaResult<MicAudioSlice> =
    if micPipeIsRevoked pipeKva expectedGen then MediaErr MediaRevoked
    else
        dmaRmb ()
        let ringBytes = kRd32 pipeKva 4<bytes>
        let w = kRd64 pipeKva 16<bytes>
        let r = kRd64 pipeKva 24<bytes>
        if r >= w then MediaErr MediaRingEmpty
        else
            let avail = int (w - r)
            let off = int (r % int64 ringBytes)
            let toEnd = ringBytes - off
            let span = if avail < toEnd then avail else toEnd
            let dataOff = int64 MIC_PIPE_DATA_OFFSET + int64 off
            MediaOk
                { OffsetBytes = off
                  LengthBytes = span
                  ReadPos = r
                  WritePos = w
                  DataPaddr = paddrOf (int64 pipePaddr + dataOff)
                  DataKva = kAddL pipeKva (dataOff * 1L<bytes>) }

let micPipeAdvanceRead (pipeKva: KPtr) (expectedGen: int64) (consumedBytes: int) : MediaResult<int64> =
    if micPipeIsRevoked pipeKva expectedGen then MediaErr MediaRevoked
    elif consumedBytes < 0 then MediaErr MediaBadGrant
    else
        let w = kRd64 pipeKva 16<bytes>
        let r = kRd64 pipeKva 24<bytes>
        let avail = w - r
        if int64 consumedBytes > avail then MediaErr MediaBadGrant
        else
            let nextR = r + int64 consumedBytes
            dmaWmb ()
            kWr64 pipeKva 24<bytes> nextR
            MediaOk nextR

/// Instant fail-closed revocation: bumps generation, marks revoked, and
/// zeroizes ALL shared DMA PCM ring pages so no residual audio leaks.
let micPipeRevokeAndZeroize (pipeKva: KPtr) (newGeneration: int64) : unit =
    if not (kIsNull pipeKva) && kRd32 pipeKva 0<bytes> = MIC_PIPE_MAGIC then
        let ringBytes = kRd32 pipeKva 4<bytes>
        kWr32 pipeKva 12<bytes> 1
        kWr64 pipeKva 32<bytes> newGeneration
        if ringBytes > 0 then
            kZero (micPipeDataKva pipeKva) (ringBytes * 1<bytes>)
        dmaWmb ()
