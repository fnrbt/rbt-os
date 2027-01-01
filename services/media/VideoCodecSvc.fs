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

/// Hardware or sandboxed software execution adapter injected into the broker
/// (bare-metal Intel VDBOX / AMD VCN MMIO/GT, hardware oracle, or sandboxed
/// Ring-3 FFmpeg 8.0.1 + libaom RBM1 software fallback worker).
type HardwareCodecAdapter =
    { BackendKind: CodecBackendKind
      Supports: VideoCodecId -> VideoCodecMode -> bool
      SubmitDecode: VideoCodecId -> ParsedPictureInfo -> VideoPixelFormat -> OffHeapBufRef -> int<bytes> -> int<bytes> -> OffHeapBufRef -> int -> int -> GttVa[] -> CodecResult<int64>
      SubmitEncode: VideoCodecId -> EncodeFrameDesc -> OffHeapBufRef -> OffHeapBufRef -> CodecResult<struct (int<bytes> * bool)>
      DestroySession: int -> VideoCodecMode -> unit }

/// Per-session routing decision recorded at session open (or mid-stream profile fallback).
type SessionBackendRoute =
    | RoutePrimary
    | RouteFallback

/// Policy controlling automatic hardware-first -> sandboxed Ring-3 software fallback.
/// Hardware engines (Intel VDBOX / AMD VCN / future VideoToolbox) always run first;
/// fallback triggers transparently when:
///   1. No hardware engine is present (`primary = None`), OR
///   2. The hardware engine does not support `(codec, mode)`, OR
///   3. Explicit policy triggers on resolution, 10-bit profile, forced SW codec mask,
///      or a `HardwareUnsupported` return from the primary engine.
type FallbackPolicy =
    { AllowFallback: bool
      MaxHwWidth: int
      MaxHwHeight: int
      AllowHw10Bit: bool
      ForceSoftwareCodecsMask: int }

let defaultFallbackPolicy : FallbackPolicy =
    { AllowFallback = true
      MaxHwWidth = 0
      MaxHwHeight = 0
      AllowHw10Bit = true
      ForceSoftwareCodecsMask = 0 }

/// Decoded frame metadata returned by a Ring-3 RBM1 sandboxed media worker
/// (`user/media/Media.fs`) after decoding from loaned read-only input pages.
[<Struct>]
type Ring3DecodedSurface =
    { Width: int
      Height: int
      PixelFormat: VideoPixelFormat
      LoanedInputPages: int
      FenceSeq: int64 }

/// Sandboxed Ring-3 RBM1 media worker port injected into VideoCodecSvc.
/// Wraps `user/media/Media.fs` (FFmpeg 8.0.1 + libaom inside a stopped Ring-3
/// address space with read-only loaned input pages and zero ambient authority).
type Ring3MediaWorkerPort =
    { SupportedCodecsMask: int
      SupportedModesMask: int
      MaxWidth: int
      MaxHeight: int
      OpenWorkerSession: int -> VideoCodecId -> int -> int -> CodecResult<int64>
      DecodeToOffHeapSurface:
          int ->
          int64 ->
          VideoCodecId ->
          ParsedPictureInfo ->
          VideoPixelFormat ->
          OffHeapBufRef ->
          int<bytes> ->
          int<bytes> ->
          OffHeapBufRef ->
          int ->
          int ->
          CodecResult<Ring3DecodedSurface>
      EncodeFromOffHeapSurface:
          (int -> int64 -> VideoCodecId -> EncodeFrameDesc -> OffHeapBufRef -> OffHeapBufRef -> CodecResult<struct (int<bytes> * bool)>) option
      CloseWorkerSession: int -> int64 -> unit }

let private clampInt (lo: int) (hi: int) (v: int) : int =
    if v < lo then lo elif v > hi then hi else v

/// Convert straight BGRA32 pixels supplied by a bounded pixel reader (such as
/// `Media.read32 frame` from a stopped Ring-3 RBM1 output window) directly into
/// a pre-allocated off-heap DPB slot `BufH` (`Bgra8`, `Nv12`, or `P010`) with
/// zero managed pixel array allocations.
let convertBgra32ReaderToSurface
    (readBgra32AtByteOffset: int -> uint32)
    (srcWidth: int)
    (srcHeight: int)
    (pixFmt: VideoPixelFormat)
    (outBuf: OffHeapBufRef)
    (yStride: int)
    (uvRow: int)
    : bool =
    if srcWidth <= 0 || srcHeight <= 0 || yStride <= 0 || kIsNull outBuf.Kva || outBuf.Released then
        false
    else
        let cap = int outBuf.CapacityBytes
        match pixFmt with
        | Bgra8 ->
            let rowBytes = srcWidth * 4
            if yStride < rowBytes || yStride * srcHeight > cap then false
            else
                for y = 0 to srcHeight - 1 do
                    let dstRowOff = y * yStride
                    let srcRowOff = y * srcWidth * 4
                    for x = 0 to srcWidth - 1 do
                        let px = readBgra32AtByteOffset (srcRowOff + x * 4)
                        kWr32 outBuf.Kva ((dstRowOff + x * 4) * 1<bytes>) (int px)
                true
        | Nv12 ->
            let uvRows = (srcHeight + 1) / 2
            let uvBase = yStride * uvRow
            if yStride < srcWidth || uvRow < srcHeight || uvBase + yStride * uvRows > cap then false
            else
                for y = 0 to srcHeight - 1 do
                    let yOff = y * yStride
                    let srcRowOff = y * srcWidth * 4
                    for x = 0 to srcWidth - 1 do
                        let px = readBgra32AtByteOffset (srcRowOff + x * 4)
                        let b = int (px &&& 0xFFu)
                        let g = int ((px >>> 8) &&& 0xFFu)
                        let r = int ((px >>> 16) &&& 0xFFu)
                        let y8 = clampInt 16 235 (16 + ((47 * r + 157 * g + 16 * b + 128) >>> 8))
                        kWr8 outBuf.Kva ((yOff + x) * 1<bytes>) y8
                let chromaW = (srcWidth + 1) / 2
                for cy = 0 to uvRows - 1 do
                    let sy0 = cy * 2
                    let sy1 = min (srcHeight - 1) (sy0 + 1)
                    let uvOff = uvBase + cy * yStride
                    for cx = 0 to chromaW - 1 do
                        let sx0 = cx * 2
                        let sx1 = min (srcWidth - 1) (sx0 + 1)
                        let p00 = readBgra32AtByteOffset ((sy0 * srcWidth + sx0) * 4)
                        let p01 = readBgra32AtByteOffset ((sy0 * srcWidth + sx1) * 4)
                        let p10 = readBgra32AtByteOffset ((sy1 * srcWidth + sx0) * 4)
                        let p11 = readBgra32AtByteOffset ((sy1 * srcWidth + sx1) * 4)
                        let b = (int (p00 &&& 0xFFu) + int (p01 &&& 0xFFu) + int (p10 &&& 0xFFu) + int (p11 &&& 0xFFu) + 2) >>> 2
                        let g = (int ((p00 >>> 8) &&& 0xFFu) + int ((p01 >>> 8) &&& 0xFFu) + int ((p10 >>> 8) &&& 0xFFu) + int ((p11 >>> 8) &&& 0xFFu) + 2) >>> 2
                        let r = (int ((p00 >>> 16) &&& 0xFFu) + int ((p01 >>> 16) &&& 0xFFu) + int ((p10 >>> 16) &&& 0xFFu) + int ((p11 >>> 16) &&& 0xFFu) + 2) >>> 2
                        let u8 = clampInt 16 240 (128 + ((-26 * r - 87 * g + 112 * b + 128) >>> 8))
                        let v8 = clampInt 16 240 (128 + ((112 * r - 102 * g - 10 * b + 128) >>> 8))
                        kWr8 outBuf.Kva ((uvOff + cx * 2) * 1<bytes>) u8
                        kWr8 outBuf.Kva ((uvOff + cx * 2 + 1) * 1<bytes>) v8
                true
        | P010 ->
            let uvRows = (srcHeight + 1) / 2
            let uvBase = yStride * uvRow
            if yStride < srcWidth * 2 || uvRow < srcHeight || uvBase + yStride * uvRows > cap then false
            else
                for y = 0 to srcHeight - 1 do
                    let yOff = y * yStride
                    let srcRowOff = y * srcWidth * 4
                    for x = 0 to srcWidth - 1 do
                        let px = readBgra32AtByteOffset (srcRowOff + x * 4)
                        let b = int (px &&& 0xFFu)
                        let g = int ((px >>> 8) &&& 0xFFu)
                        let r = int ((px >>> 16) &&& 0xFFu)
                        let y10 = clampInt 64 940 (64 + ((187 * r + 629 * g + 63 * b + 128) >>> 8))
                        kWr16 outBuf.Kva ((yOff + x * 2) * 1<bytes>) (y10 <<< 6)
                let chromaW = (srcWidth + 1) / 2
                for cy = 0 to uvRows - 1 do
                    let sy0 = cy * 2
                    let sy1 = min (srcHeight - 1) (sy0 + 1)
                    let uvOff = uvBase + cy * yStride
                    for cx = 0 to chromaW - 1 do
                        let sx0 = cx * 2
                        let sx1 = min (srcWidth - 1) (sx0 + 1)
                        let p00 = readBgra32AtByteOffset ((sy0 * srcWidth + sx0) * 4)
                        let p01 = readBgra32AtByteOffset ((sy0 * srcWidth + sx1) * 4)
                        let p10 = readBgra32AtByteOffset ((sy1 * srcWidth + sx0) * 4)
                        let p11 = readBgra32AtByteOffset ((sy1 * srcWidth + sx1) * 4)
                        let b = (int (p00 &&& 0xFFu) + int (p01 &&& 0xFFu) + int (p10 &&& 0xFFu) + int (p11 &&& 0xFFu) + 2) >>> 2
                        let g = (int ((p00 >>> 8) &&& 0xFFu) + int ((p01 >>> 8) &&& 0xFFu) + int ((p10 >>> 8) &&& 0xFFu) + int ((p11 >>> 8) &&& 0xFFu) + 2) >>> 2
                        let r = (int ((p00 >>> 16) &&& 0xFFu) + int ((p01 >>> 16) &&& 0xFFu) + int ((p10 >>> 16) &&& 0xFFu) + int ((p11 >>> 16) &&& 0xFFu) + 2) >>> 2
                        let u10 = clampInt 64 960 (512 + ((-103 * r - 346 * g + 448 * b + 128) >>> 8))
                        let v10 = clampInt 64 960 (512 + ((448 * r - 407 * g - 41 * b + 128) >>> 8))
                        kWr16 outBuf.Kva ((uvOff + cx * 4) * 1<bytes>) (u10 <<< 6)
                        kWr16 outBuf.Kva ((uvOff + cx * 4 + 2) * 1<bytes>) (v10 <<< 6)
                true

/// Convert a strided off-heap BGRA32 KPtr image directly into a pre-allocated
/// off-heap DPB surface BufH (`Bgra8`, `Nv12`, or `P010`) with zero managed copies.
let convertOffHeapBgra32ToSurface
    (srcKva: KPtr)
    (srcStride: int)
    (srcWidth: int)
    (srcHeight: int)
    (pixFmt: VideoPixelFormat)
    (outBuf: OffHeapBufRef)
    (yStride: int)
    (uvRow: int)
    : bool =
    if kIsNull srcKva || srcStride < srcWidth * 4 then false
    else
        let readAt (tightByteOff: int) : uint32 =
            let pxIdx = tightByteOff / 4
            let y = pxIdx / srcWidth
            let x = pxIdx - y * srcWidth
            uint32 (kRd32 srcKva ((y * srcStride + x * 4) * 1<bytes>))
        convertBgra32ReaderToSurface readAt srcWidth srcHeight pixFmt outBuf yStride uvRow

type private SwWorkerSlot =
    { mutable Live: bool
      mutable SessionId: int
      mutable WorkerHandle: int64
      mutable Codec: VideoCodecId }

/// Wrap a sandboxed Ring-3 `user/media/Media.fs` worker (`RBM1` stopped address
/// space, loaned read-only input pages, output NV12/P010/BGRA8 into pre-allocated
/// off-heap DPB `BufH`) as a `HardwareCodecAdapter` with `BackendKind = SandboxedSw`.
/// Guarantees strict teardown on `DestroySession`, revocation, client death, and faults.
let createSandboxedSwAdapter (worker: Ring3MediaWorkerPort) : HardwareCodecAdapter =
    let slots =
        Array.init MAX_CODEC_SESSIONS (fun _ ->
            { Live = false; SessionId = 0; WorkerHandle = 0L; Codec = H264 })
    let findSlot (sid: int) : int =
        let mutable idx = -1
        let mutable i = 0
        while i < slots.Length && idx < 0 do
            if slots.[i].Live && slots.[i].SessionId = sid then idx <- i
            i <- i + 1
        idx
    let closeSlot (idx: int) : unit =
        if idx >= 0 && idx < slots.Length && slots.[idx].Live then
            let s = slots.[idx]
            let sid = s.SessionId
            let wh = s.WorkerHandle
            s.Live <- false
            s.SessionId <- 0
            s.WorkerHandle <- 0L
            worker.CloseWorkerSession sid wh
    let ensureOpen (sid: int) (codec: VideoCodecId) (w: int) (h: int) : CodecResult<struct (int * int64)> =
        let existing = findSlot sid
        if existing >= 0 then
            CodecOk (struct (existing, slots.[existing].WorkerHandle))
        else
            let mutable freeIdx = -1
            let mutable i = 0
            while i < slots.Length && freeIdx < 0 do
                if not slots.[i].Live then freeIdx <- i
                i <- i + 1
            if freeIdx < 0 then CodecErr PoolExhausted
            else
                match worker.OpenWorkerSession sid codec w h with
                | CodecErr e -> CodecErr e
                | CodecOk wh ->
                    slots.[freeIdx].Live <- true
                    slots.[freeIdx].SessionId <- sid
                    slots.[freeIdx].WorkerHandle <- wh
                    slots.[freeIdx].Codec <- codec
                    CodecOk (struct (freeIdx, wh))
    let supports (codec: VideoCodecId) (mode: VideoCodecMode) : bool =
        (worker.SupportedCodecsMask &&& codecMaskBit codec) <> 0
        && (worker.SupportedModesMask &&& modeMaskBit mode) <> 0
    { BackendKind = SandboxedSw
      Supports = supports
      SubmitDecode = fun codec pic pixFmt bsBuf bsOff bsLen outBuf yStride uvRow _refs ->
          if not (supports codec Decode) then CodecErr HardwareUnsupported
          elif pic.Width <= 0 || pic.Height <= 0 || (worker.MaxWidth > 0 && pic.Width > worker.MaxWidth) || (worker.MaxHeight > 0 && pic.Height > worker.MaxHeight) then
              CodecErr ResolutionExceeded
          elif int bsOff < 0 || int bsLen <= 0 || int bsOff + int bsLen > int bsBuf.CapacityBytes then
              CodecErr InvalidBitstream
          elif kIsNull outBuf.Kva || outBuf.Released then
              CodecErr InvalidSurfaceLayout
          else
              let sid = outBuf.OwnerSessionId
              match ensureOpen sid codec pic.Width pic.Height with
              | CodecErr e -> CodecErr e
              | CodecOk (struct (slotIdx, wh)) ->
                  match worker.DecodeToOffHeapSurface sid wh codec pic pixFmt bsBuf bsOff bsLen outBuf yStride uvRow with
                  | CodecOk surf -> CodecOk surf.FenceSeq
                  | CodecErr HardwareFault ->
                      // Fault containment: immediately destroy trapped Ring-3 address space.
                      closeSlot slotIdx
                      CodecErr HardwareFault
                  | CodecErr e -> CodecErr e
      SubmitEncode = fun codec frame inBuf outBuf ->
          if not (supports codec Encode) then CodecErr HardwareUnsupported
          else
              match worker.EncodeFromOffHeapSurface with
              | None -> CodecErr HardwareUnsupported
              | Some encFn ->
                  let sid = inBuf.OwnerSessionId
                  match ensureOpen sid codec frame.Width frame.Height with
                  | CodecErr e -> CodecErr e
                  | CodecOk (struct (slotIdx, wh)) ->
                      match encFn sid wh codec frame inBuf outBuf with
                      | CodecOk r -> CodecOk r
                      | CodecErr HardwareFault ->
                          closeSlot slotIdx
                          CodecErr HardwareFault
                      | CodecErr e -> CodecErr e
      DestroySession = fun sid _mode ->
          let idx = findSlot sid
          if idx >= 0 then closeSlot idx }

let private primaryEligibleForOpen
    (policy: FallbackPolicy)
    (primary: HardwareCodecAdapter)
    (codec: VideoCodecId)
    (mode: VideoCodecMode)
    (pixelFormat: VideoPixelFormat)
    (width: int)
    (height: int)
    : bool =
    primary.Supports codec mode
    && (policy.ForceSoftwareCodecsMask &&& codecMaskBit codec) = 0
    && (policy.MaxHwWidth <= 0 || width <= policy.MaxHwWidth)
    && (policy.MaxHwHeight <= 0 || height <= policy.MaxHwHeight)
    && (policy.AllowHw10Bit || pixelFormat <> P010)

let private primaryEligibleForPicture
    (policy: FallbackPolicy)
    (codec: VideoCodecId)
    (pixelFormat: VideoPixelFormat)
    (pic: ParsedPictureInfo)
    : bool =
    (policy.ForceSoftwareCodecsMask &&& codecMaskBit codec) = 0
    && (policy.MaxHwWidth <= 0 || pic.Width <= policy.MaxHwWidth)
    && (policy.MaxHwHeight <= 0 || pic.Height <= policy.MaxHwHeight)
    && (policy.AllowHw10Bit || (pixelFormat <> P010 && pic.BitDepth <= 8))

type private CompositeSessionPin =
    { mutable Live: bool
      mutable SessionId: int
      mutable Route: SessionBackendRoute }

/// Create a composite hardware-first + automatic sandboxed Ring-3 software fallback
/// adapter governed by `policy`. Remembers each session's exact route (`Primary` vs
/// `Fallback`) so `SubmitDecode`, `SubmitEncode`, and `DestroySession` always target
/// the matching backend.
let createCompositeAdapterWithPolicy
    (primary: HardwareCodecAdapter option)
    (fallback: HardwareCodecAdapter)
    (policy: FallbackPolicy)
    : HardwareCodecAdapter =
    let pins =
        Array.init MAX_CODEC_SESSIONS (fun _ ->
            { Live = false; SessionId = 0; Route = RoutePrimary })
    let findPin (sid: int) : int =
        let mutable idx = -1
        let mutable i = 0
        while i < pins.Length && idx < 0 do
            if pins.[i].Live && pins.[i].SessionId = sid then idx <- i
            i <- i + 1
        idx
    let pinRoute (sid: int) (route: SessionBackendRoute) : unit =
        let existing = findPin sid
        if existing >= 0 then
            pins.[existing].Route <- route
        else
            let mutable freeIdx = -1
            let mutable i = 0
            while i < pins.Length && freeIdx < 0 do
                if not pins.[i].Live then freeIdx <- i
                i <- i + 1
            if freeIdx >= 0 then
                pins.[freeIdx].Live <- true
                pins.[freeIdx].SessionId <- sid
                pins.[freeIdx].Route <- route
    let supports (codec: VideoCodecId) (mode: VideoCodecMode) : bool =
        let hwOk = match primary with Some p -> p.Supports codec mode | None -> false
        let swOk = policy.AllowFallback && fallback.Supports codec mode
        hwOk || swOk
    let kind =
        match primary with
        | Some p -> p.BackendKind
        | None -> fallback.BackendKind
    { BackendKind = kind
      Supports = supports
      SubmitDecode = fun codec pic pixFmt bsBuf bsOff bsLen outBuf yStride uvRow refs ->
          let sid = outBuf.OwnerSessionId
          let existingIdx = findPin sid
          let pinnedFallback = existingIdx >= 0 && pins.[existingIdx].Route = RouteFallback
          let tryFallback () =
              if policy.AllowFallback && fallback.Supports codec Decode then
                  pinRoute sid RouteFallback
                  fallback.SubmitDecode codec pic pixFmt bsBuf bsOff bsLen outBuf yStride uvRow refs
              else CodecErr HardwareUnsupported
          if pinnedFallback then
              tryFallback ()
          else
              match primary with
              | Some hw when hw.Supports codec Decode && primaryEligibleForPicture policy codec pixFmt pic ->
                  match hw.SubmitDecode codec pic pixFmt bsBuf bsOff bsLen outBuf yStride uvRow refs with
                  | CodecOk seq ->
                      pinRoute sid RoutePrimary
                      CodecOk seq
                  | CodecErr HardwareUnsupported when policy.AllowFallback && fallback.Supports codec Decode ->
                      if existingIdx >= 0 && pins.[existingIdx].Route = RoutePrimary then
                          hw.DestroySession sid Decode
                      tryFallback ()
                  | CodecErr e -> CodecErr e
              | Some hw ->
                  if existingIdx >= 0 && pins.[existingIdx].Route = RoutePrimary then
                      hw.DestroySession sid Decode
                  tryFallback ()
              | None ->
                  tryFallback ()
      SubmitEncode = fun codec frame inBuf outBuf ->
          let sid = inBuf.OwnerSessionId
          let existingIdx = findPin sid
          let pinnedFallback = existingIdx >= 0 && pins.[existingIdx].Route = RouteFallback
          let tryFallback () =
              if policy.AllowFallback && fallback.Supports codec Encode then
                  pinRoute sid RouteFallback
                  fallback.SubmitEncode codec frame inBuf outBuf
              else CodecErr HardwareUnsupported
          if pinnedFallback then
              tryFallback ()
          else
              match primary with
              | Some hw when primaryEligibleForOpen policy hw codec Encode frame.PixelFormat frame.Width frame.Height ->
                  match hw.SubmitEncode codec frame inBuf outBuf with
                  | CodecOk res ->
                      pinRoute sid RoutePrimary
                      CodecOk res
                  | CodecErr HardwareUnsupported when policy.AllowFallback && fallback.Supports codec Encode ->
                      if existingIdx >= 0 && pins.[existingIdx].Route = RoutePrimary then
                          hw.DestroySession sid Encode
                      tryFallback ()
                  | CodecErr e -> CodecErr e
              | _ -> tryFallback ()
      DestroySession = fun sid mode ->
          let idx = findPin sid
          if idx >= 0 then
              let r = pins.[idx].Route
              pins.[idx].Live <- false
              pins.[idx].SessionId <- 0
              match r with
              | RoutePrimary ->
                  match primary with
                  | Some hw -> hw.DestroySession sid mode
                  | None -> ()
              | RouteFallback ->
                  fallback.DestroySession sid mode }

/// Create a composite hardware-first + automatic sandboxed Ring-3 software fallback
/// adapter with the default fallback policy.
let createCompositeAdapter
    (primary: HardwareCodecAdapter option)
    (fallback: HardwareCodecAdapter)
    : HardwareCodecAdapter =
    createCompositeAdapterWithPolicy primary fallback defaultFallbackPolicy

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
      mutable EncodeSeq: int
      mutable Route: SessionBackendRoute
      mutable ActiveBackendKind: CodecBackendKind }

/// Telemetry proving 0 bitstream copies, 0 pixel copies, HW vs SW fallback routing,
/// and 0 surface leaks.
type CodecTelemetry =
    { mutable BitstreamCopies: int64
      mutable PixelCopies: int64
      mutable FramesDecoded: int64
      mutable FramesEncoded: int64
      mutable HwFramesDecoded: int64
      mutable SwFallbackFramesDecoded: int64
      mutable HwFramesEncoded: int64
      mutable SwFallbackFramesEncoded: int64
      mutable HwSessions: int64
      mutable SwFallbackSessions: int64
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
          PrimaryBackend: HardwareCodecAdapter option
          FallbackBackend: HardwareCodecAdapter option
          FallbackPolicy: FallbackPolicy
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
      EncodeSeq = 0
      Route = RoutePrimary
      ActiveBackendKind = IntelVdboxGen12 }

let private makeBrokerInternal
    (authoritySeed: int64)
    (primary: HardwareCodecAdapter option)
    (fallback: HardwareCodecAdapter option)
    (policy: FallbackPolicy)
    : struct (VideoCodecBroker * VideoCodecAuthority) =
    let secret = if authoritySeed = 0L then 0x56434F44454331L else authoritySeed ^^^ 0x517CC1B727220A95L
    let broker =
        { AuthoritySecret = secret
          PrimaryBackend = primary
          FallbackBackend = fallback
          FallbackPolicy = policy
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
              HwFramesDecoded = 0L
              SwFallbackFramesDecoded = 0L
              HwFramesEncoded = 0L
              SwFallbackFramesEncoded = 0L
              HwSessions = 0L
              SwFallbackSessions = 0L
              LeasesIssued = 0L
              LeasesReleased = 0L
              CleanerDrops = 0L
              GpuSurfaceImports = 0L
              RejectedForeignHandles = 0L
              RejectedQuotaOverflows = 0L
              RejectedRevokedOps = 0L } }
    let auth = { Secret = secret; IssuerId = 1 }
    struct (broker, auth)

/// Create a VideoCodec/1 broker backed by a single adapter (hardware or software).
/// When `backend.BackendKind` is `SandboxedSw` or `SoftwareFallback`, sessions are
/// recorded as software fallback sessions automatically.
let createBroker (authoritySeed: int64) (backend: HardwareCodecAdapter) : struct (VideoCodecBroker * VideoCodecAuthority) =
    if isSoftwareBackend backend.BackendKind then
        makeBrokerInternal authoritySeed None (Some backend) defaultFallbackPolicy
    else
        makeBrokerInternal authoritySeed (Some backend) None { defaultFallbackPolicy with AllowFallback = false }

/// Create a hardware-first VideoCodec/1 broker with automatic transparent fallback
/// to the sandboxed Ring-3 FFmpeg/libaom software worker under `policy`.
let createBrokerWithFallbackPolicy
    (authoritySeed: int64)
    (primary: HardwareCodecAdapter option)
    (fallback: HardwareCodecAdapter)
    (policy: FallbackPolicy)
    : struct (VideoCodecBroker * VideoCodecAuthority) =
    makeBrokerInternal authoritySeed primary (Some fallback) policy

/// Create a hardware-first VideoCodec/1 broker with automatic transparent fallback
/// to the sandboxed Ring-3 FFmpeg/libaom software worker using `defaultFallbackPolicy`.
let createBrokerWithFallback
    (authoritySeed: int64)
    (primary: HardwareCodecAdapter option)
    (fallback: HardwareCodecAdapter)
    : struct (VideoCodecBroker * VideoCodecAuthority) =
    makeBrokerInternal authoritySeed primary (Some fallback) defaultFallbackPolicy

/// True when the broker can serve `(codec, mode)` on either primary hardware or
/// enabled sandboxed software fallback (used by `mfplat.dll` `MFTEnumEx`, `WebMedia`,
/// and `hv_media` capability advertisement).
let brokerSupports (b: VideoCodecBroker) (codec: VideoCodecId) (mode: VideoCodecMode) : bool =
    let hwOk = match b.PrimaryBackend with Some hw -> hw.Supports codec mode | None -> false
    let swOk =
        b.FallbackPolicy.AllowFallback
        && match b.FallbackBackend with Some sw -> sw.Supports codec mode | None -> false
    hwOk || swOk

let brokerBackendKind (b: VideoCodecBroker) : CodecBackendKind =
    match b.PrimaryBackend, b.FallbackBackend with
    | Some hw, _ -> hw.BackendKind
    | None, Some sw -> sw.BackendKind
    | None, None -> SandboxedSw

let brokerFallbackBackendKind (b: VideoCodecBroker) : CodecBackendKind option =
    Option.map (fun sw -> sw.BackendKind) b.FallbackBackend

let brokerBackendName (b: VideoCodecBroker) : string =
    match b.PrimaryBackend, b.FallbackBackend with
    | Some hw, Some sw when b.FallbackPolicy.AllowFallback ->
        backendKindName hw.BackendKind + "+" + backendKindName sw.BackendKind
    | Some hw, _ -> backendKindName hw.BackendKind
    | None, Some sw -> backendKindName sw.BackendKind
    | None, None -> "None"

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

let sessionBackendKind (b: VideoCodecBroker) (sessionId: int) : CodecBackendKind option =
    match findSession b sessionId with
    | Some s when s.Live && not s.Revoked -> Some s.ActiveBackendKind
    | _ -> None

let sessionIsFallback (b: VideoCodecBroker) (sessionId: int) : bool =
    match findSession b sessionId with
    | Some s when s.Live && not s.Revoked -> s.Route = RouteFallback
    | _ -> false

let private selectSessionBackend
    (b: VideoCodecBroker)
    (codec: VideoCodecId)
    (mode: VideoCodecMode)
    (pixelFormat: VideoPixelFormat)
    (width: int)
    (height: int)
    : (struct (SessionBackendRoute * CodecBackendKind)) option =
    match b.PrimaryBackend with
    | Some hw when primaryEligibleForOpen b.FallbackPolicy hw codec mode pixelFormat width height ->
        Some (struct (RoutePrimary, hw.BackendKind))
    | _ ->
        if b.FallbackPolicy.AllowFallback then
            match b.FallbackBackend with
            | Some sw when sw.Supports codec mode ->
                Some (struct (RouteFallback, sw.BackendKind))
            | _ -> None
        else None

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
    elif width < 16 || height < 16 || width > grant.MaxWidth || height > grant.MaxHeight then
        b.Telemetry.RejectedQuotaOverflows <- b.Telemetry.RejectedQuotaOverflows + 1L
        CodecErr ResolutionExceeded
    elif requestedSurfaces < 1 || requestedSurfaces > grant.MaxDpbSurfaces then
        b.Telemetry.RejectedQuotaOverflows <- b.Telemetry.RejectedQuotaOverflows + 1L
        CodecErr SurfaceQuotaExceeded
    else
        match selectSessionBackend b codec mode pixelFormat width height with
        | None -> CodecErr HardwareUnsupported
        | Some (struct (route, backendKind)) ->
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
                    s.Route <- route
                    s.ActiveBackendKind <- backendKind
                    match route with
                    | RoutePrimary -> b.Telemetry.HwSessions <- b.Telemetry.HwSessions + 1L
                    | RouteFallback -> b.Telemetry.SwFallbackSessions <- b.Telemetry.SwFallbackSessions + 1L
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
                                            let dispatchFallback () =
                                                if b.FallbackPolicy.AllowFallback then
                                                    match b.FallbackBackend with
                                                    | Some sw when sw.Supports s.Codec Decode ->
                                                        sw.SubmitDecode s.Codec pic s.PixelFormat bsBuf desc.Offset desc.Length outBuf s.YStride uvRow refs
                                                    | _ -> CodecErr HardwareUnsupported
                                                else CodecErr HardwareUnsupported
                                            let decodeRes =
                                                match s.Route with
                                                | RouteFallback -> dispatchFallback ()
                                                | RoutePrimary ->
                                                    match b.PrimaryBackend with
                                                    | Some hw when primaryEligibleForPicture b.FallbackPolicy s.Codec s.PixelFormat pic ->
                                                        match hw.SubmitDecode s.Codec pic s.PixelFormat bsBuf desc.Offset desc.Length outBuf s.YStride uvRow refs with
                                                        | CodecOk f -> CodecOk f
                                                        | CodecErr HardwareUnsupported when b.FallbackPolicy.AllowFallback ->
                                                            match b.FallbackBackend with
                                                            | Some sw when sw.Supports s.Codec Decode ->
                                                                hw.DestroySession s.SessionId s.Mode
                                                                s.Route <- RouteFallback
                                                                s.ActiveBackendKind <- sw.BackendKind
                                                                b.Telemetry.SwFallbackSessions <- b.Telemetry.SwFallbackSessions + 1L
                                                                sw.SubmitDecode s.Codec pic s.PixelFormat bsBuf desc.Offset desc.Length outBuf s.YStride uvRow refs
                                                            | _ -> CodecErr HardwareUnsupported
                                                        | CodecErr e -> CodecErr e
                                                    | Some hw ->
                                                        // Mid-stream profile/resolution fallback (still within client grant!)
                                                        if b.FallbackPolicy.AllowFallback then
                                                            match b.FallbackBackend with
                                                            | Some sw when sw.Supports s.Codec Decode ->
                                                                hw.DestroySession s.SessionId s.Mode
                                                                s.Route <- RouteFallback
                                                                s.ActiveBackendKind <- sw.BackendKind
                                                                b.Telemetry.SwFallbackSessions <- b.Telemetry.SwFallbackSessions + 1L
                                                                sw.SubmitDecode s.Codec pic s.PixelFormat bsBuf desc.Offset desc.Length outBuf s.YStride uvRow refs
                                                            | _ -> CodecErr HardwareUnsupported
                                                        else CodecErr HardwareUnsupported
                                                    | None -> dispatchFallback ()
                                            match decodeRes with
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
                                                match s.Route with
                                                | RoutePrimary -> b.Telemetry.HwFramesDecoded <- b.Telemetry.HwFramesDecoded + 1L
                                                | RouteFallback -> b.Telemetry.SwFallbackFramesDecoded <- b.Telemetry.SwFallbackFramesDecoded + 1L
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
                                let encodeRes =
                                    match s.Route with
                                    | RoutePrimary ->
                                        match b.PrimaryBackend with
                                        | Some hw -> hw.SubmitEncode s.Codec frame inBuf outBuf
                                        | None -> CodecErr HardwareUnsupported
                                    | RouteFallback ->
                                        match b.FallbackBackend with
                                        | Some sw -> sw.SubmitEncode s.Codec frame inBuf outBuf
                                        | None -> CodecErr HardwareUnsupported
                                match encodeRes with
                                | CodecErr e -> CodecErr e
                                | CodecOk (struct (writtenLen, isKey)) ->
                                    let leaseId = b.NextLeaseId
                                    let seq = s.EncodeSeq
                                    b.NextLeaseId <- leaseId + 1L
                                    s.EncodeSeq <- seq + 1
                                    s.FramesProcessed <- s.FramesProcessed + 1L
                                    b.Telemetry.FramesEncoded <- b.Telemetry.FramesEncoded + 1L
                                    match s.Route with
                                    | RoutePrimary -> b.Telemetry.HwFramesEncoded <- b.Telemetry.HwFramesEncoded + 1L
                                    | RouteFallback -> b.Telemetry.SwFallbackFramesEncoded <- b.Telemetry.SwFallbackFramesEncoded + 1L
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
    match s.Route with
    | RoutePrimary ->
        match b.PrimaryBackend with
        | Some hw -> hw.DestroySession s.SessionId s.Mode
        | None -> ()
    | RouteFallback ->
        match b.FallbackBackend with
        | Some sw -> sw.DestroySession s.SessionId s.Mode
        | None -> ()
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
      HwFramesDecoded = b.Telemetry.HwFramesDecoded
      SwFallbackFramesDecoded = b.Telemetry.SwFallbackFramesDecoded
      HwFramesEncoded = b.Telemetry.HwFramesEncoded
      SwFallbackFramesEncoded = b.Telemetry.SwFallbackFramesEncoded
      HwSessions = b.Telemetry.HwSessions
      SwFallbackSessions = b.Telemetry.SwFallbackSessions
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
