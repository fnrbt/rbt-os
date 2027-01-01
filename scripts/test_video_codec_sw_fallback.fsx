// dotnet fsi -d:HOST_TEST scripts/test_video_codec_sw_fallback.fsx
// End-to-end verification of Stream CODEC-SW-FALLBACK:
//   Wires RBT-OS's 0-copy sandboxed Ring-3 FFmpeg 8.0.1 + libaom (`user/media/Media.fs`,
//   RBM1 stopped address space, loaned read-only input pages) as the automatic software
//   fallback backend inside `services/media/VideoCodecSvc.fs` (Wave M6 `VideoCodec/1`).
//
// Proves:
//   1. Wire compatibility for `CodecBackendKind.SandboxedSw` + off-heap BGRA32 ->
//      { Bgra8 | Nv12 | P010 } conversion with zero managed pixel buffers.
//   2. HW-capable codec (H.264 on Intel Gen9 VDBOX / AMD VCN 2.2) takes the HW path
//      (`SwFallbackFramesDecoded = 0`, Ring-3 worker untouched).
//   3. Unsupported codec on older HW (AV1 on Gen9 CFL 0x3E98 & AMD VCN 2.2 Cezanne)
//      transparently falls back to `SandboxedSw` Ring-3 worker while H.264 runs
//      simultaneously on HW!
//   4. Explicit `FallbackPolicy` triggers on unsupported resolution, 10-bit profile,
//      forced SW codec mask, and mid-stream SPS profile/resolution escalation.
//   5. No-HW machine (`primary = None`) serves H.264/HEVC/VP9/AV1 seamlessly through
//      the exact same `VideoCodecClient` API (so `mfplat.dll`, `WebMedia`, `hv_media`,
//      Waydroid require zero changes).
//   6. Capability confinement, attenuation, foreign-handle rejection, Ring-3 fault
//      containment, client death, and live mid-stream revocation tear down Ring-3
//      fallback sessions cleanly with 0 leaks (`ActiveLeasedSurfaces = 0`,
//      `ActiveBuffers = 0`, `LiveWorkerSessions = 0`, `BitstreamCopies = 0`).
#load "../tools/hostbuild/layer/HostPrelude.fs"
#load "../os/rc_attrs.fs"
#load "../os/units.fs"
#load "../tools/hostbuild/layer/HostMem.fs"
#load "../tools/hostbuild/layer/VirtualClock.fs"
#load "../tools/hostbuild/layer/HostIrq.fs"
#load "../tools/hostbuild/layer/Raw.fs"
#load "../os/addr.fs"
#load "../os/arch/x64/hw.fs"
#load "../os/arch/x64/pci.fs"
#load "../os/time.fs"
#load "../os/hw.fs"
#load "../os/mem.fs"
#load "../lib/protocols/VideoCodecWire.fs"
#load "../drivers/graphics/intel/vdbox_decode.fs"
#load "../drivers/graphics/amd/vcn_codec.fs"
#load "../services/media/VideoCodecSvc.fs"

open System
open HostLayer
open VideoCodecWire
open IntelVdboxDecode
open AmdVcnCodec
open VideoCodecSvc

let mutable passed = 0
let mutable failed = 0

let check name cond =
    if cond then passed <- passed + 1
    else
        failed <- failed + 1
        printfn "FAIL: %s" name

let allocZeroed (bytes: int) : struct (PAddr * KPtr * DmaAddr * GttVa) =
    let p = HostMem.allocPhys (int64 bytes)
    let k = HostMem.physToKva p
    kZero (kptrOf k) (bytes * 1<bytes>)
    let pa = paddrOf p
    let kva = kptrOf k
    let dma = dmaOfPaddr pa
    let gtt = gttVaFromDma dma
    struct (pa, kva, dma, gtt)

let writeOffHeapBytes (kva: KPtr) (off: int) (data: byte[]) =
    for i = 0 to data.Length - 1 do
        kWr8 kva ((off + i) * 1<bytes>) (int data.[i])

type TestBitPacker() =
    let bytes = ResizeArray<byte>()
    let mutable cur = 0
    let mutable bits = 0
    member _.WriteBits(v: int, n: int) =
        for i = n - 1 downto 0 do
            cur <- (cur <<< 1) ||| ((v >>> i) &&& 1)
            bits <- bits + 1
            if bits = 8 then
                bytes.Add(byte cur)
                cur <- 0
                bits <- 0
    member this.WriteUE(v: int) =
        let code = v + 1
        let mutable len = 0
        let mutable t = code
        while t > 0 do
            len <- len + 1
            t <- t >>> 1
        let zeros = len - 1
        if zeros > 0 then this.WriteBits(0, zeros)
        this.WriteBits(code, len)
    member this.WriteSE(v: int) =
        let code = if v <= 0 then -2 * v else 2 * v - 1
        this.WriteUE(code)
    member _.ToBytes() =
        if bits > 0 then
            bytes.Add(byte (cur <<< (8 - bits)))
            cur <- 0
            bits <- 0
        bytes.ToArray()

let buildH264IdrAccessUnit (width: int) (height: int) : byte[] =
    let mbW = (width + 15) / 16
    let mbH = (height + 15) / 16
    let cropR = (mbW * 16 - width) / 2
    let cropB = (mbH * 16 - height) / 2
    let sps = TestBitPacker()
    sps.WriteBits(100, 8); sps.WriteBits(0, 8); sps.WriteBits(40, 8)
    sps.WriteUE(0); sps.WriteUE(1); sps.WriteUE(0); sps.WriteUE(0)
    sps.WriteBits(0, 1); sps.WriteBits(0, 1); sps.WriteUE(0); sps.WriteUE(0); sps.WriteUE(0)
    sps.WriteUE(4); sps.WriteBits(0, 1); sps.WriteUE(mbW - 1); sps.WriteUE(mbH - 1)
    sps.WriteBits(1, 1); sps.WriteBits(1, 1)
    if cropR > 0 || cropB > 0 then
        sps.WriteBits(1, 1); sps.WriteUE(0); sps.WriteUE(cropR); sps.WriteUE(0); sps.WriteUE(cropB)
    else sps.WriteBits(0, 1)
    sps.WriteBits(0, 1)

    let pps = TestBitPacker()
    pps.WriteUE(0); pps.WriteUE(0); pps.WriteBits(1, 1); pps.WriteBits(0, 1)
    pps.WriteUE(0); pps.WriteUE(0); pps.WriteUE(0); pps.WriteBits(0, 1); pps.WriteBits(0, 2)
    pps.WriteSE(-2); pps.WriteSE(0); pps.WriteSE(0); pps.WriteBits(1, 1)

    let sl = TestBitPacker()
    sl.WriteUE(0); sl.WriteUE(7); sl.WriteUE(0); sl.WriteBits(0, 4); sl.WriteUE(1); sl.WriteSE(0); sl.WriteBits(0xAB, 8)

    let out = ResizeArray<byte>()
    let emitNal (nalHdr: byte) (rbsp: byte[]) =
        out.AddRange([| 0uy; 0uy; 0uy; 1uy; nalHdr |])
        let mutable zeros = 0
        for b in rbsp do
            if zeros = 2 && b <= 3uy then
                out.Add(3uy)
                zeros <- 0
            out.Add(b)
            zeros <- if b = 0uy then zeros + 1 else 0
    emitNal 0x67uy (sps.ToBytes())
    emitNal 0x68uy (pps.ToBytes())
    emitNal 0x65uy (sl.ToBytes())
    out.ToArray()

let buildHevcIdrAccessUnit (width: int) (height: int) (bitDepth: int) : byte[] =
    let sps = TestBitPacker()
    sps.WriteBits(0, 4); sps.WriteBits(0, 3); sps.WriteBits(1, 1)
    for _ = 0 to 11 do sps.WriteBits(0, 8)
    sps.WriteUE(0); sps.WriteUE(1); sps.WriteUE(width); sps.WriteUE(height)
    sps.WriteBits(0, 1); sps.WriteUE(bitDepth - 8); sps.WriteUE(bitDepth - 8); sps.WriteBits(0x80, 8)
    let out = ResizeArray<byte>()
    out.AddRange([| 0uy; 0uy; 0uy; 1uy; 0x42uy; 0x01uy |])
    out.AddRange(sps.ToBytes())
    out.AddRange([| 0uy; 0uy; 0uy; 1uy; 0x26uy; 0x01uy; 0xAFuy; 0x08uy; 0x11uy; 0x22uy |])
    out.ToArray()

let buildVp9Keyframe (width: int) (height: int) (profile: int) : byte[] =
    let bp = TestBitPacker()
    bp.WriteBits(2, 2); bp.WriteBits(profile &&& 1, 1); bp.WriteBits((profile >>> 1) &&& 1, 1)
    if profile = 3 then bp.WriteBits(0, 1)
    bp.WriteBits(0, 1); bp.WriteBits(0, 1); bp.WriteBits(1, 1); bp.WriteBits(0, 1)
    bp.WriteBits(0x49, 8); bp.WriteBits(0x83, 8); bp.WriteBits(0x42, 8)
    if profile >= 2 then bp.WriteBits(0, 1)
    bp.WriteBits(2, 3); bp.WriteBits(0, 1)
    bp.WriteBits(width - 1, 16); bp.WriteBits(height - 1, 16); bp.WriteBits(0x55, 8)
    bp.ToBytes()

let buildAv1Keyframe (width: int) (height: int) : byte[] =
    let seq = TestBitPacker()
    seq.WriteBits(0, 3); seq.WriteBits(0, 1); seq.WriteBits(1, 1); seq.WriteBits(8, 5)
    seq.WriteBits(11, 4); seq.WriteBits(11, 4); seq.WriteBits(width - 1, 12); seq.WriteBits(height - 1, 12)
    let seqBytes = seq.ToBytes()
    let frm = TestBitPacker()
    frm.WriteBits(0, 1); frm.WriteBits(0, 2); frm.WriteBits(1, 1); frm.WriteBits(0x3C, 8)
    let frmBytes = frm.ToBytes()
    let out = ResizeArray<byte>()
    out.Add(0x0Auy); out.Add(byte seqBytes.Length); out.AddRange(seqBytes)
    out.Add(0x32uy); out.Add(byte frmBytes.Length); out.AddRange(frmBytes)
    out.ToArray()

// Simulated MMIO window for bare-metal VDBOX/VCN backends
type CaptureMmioWindow() =
    let regs = System.Collections.Generic.Dictionary<int64, int>()
    interface IIoWindow with
        member _.Read(off, _width) = int64 (match regs.TryGetValue off with true, v -> v | _ -> 0)
        member _.Write(off, _width, v) = regs.[off] <- int v

let mapIoWindow (size: int64) (w: IIoWindow) : MmioBase =
    let p = HostMem.addWindow size w
    mmioOf (HostMem.mmioMap p size)

// ============================================================================
// Simulated Sandboxed Ring-3 RBM1 Media Worker (models user/media/Media.fs:
// stopped address space per session, read-only loaned input pages, BGRA32 ->
// NV12/P010/BGRA8 direct write into DPB BufH, immediate close on teardown/fault)
// ============================================================================
type MockRing3MediaWorker() =
    let activeSessions = System.Collections.Generic.Dictionary<int, int64>()
    let mutable nextHandle = 1L
    let mutable openedCount = 0
    let mutable closedCount = 0
    let mutable decodedCount = 0
    let mutable totalLoanedPages = 0
    let mutable lastDecodedCodec : VideoCodecId option = None
    let mutable lastBitstreamPaddr = paddrOf 0L
    let mutable injectNextFault = false

    member _.OpenedCount = openedCount
    member _.ClosedCount = closedCount
    member _.LiveSessions = activeSessions.Count
    member _.DecodedCount = decodedCount
    member _.TotalLoanedPages = totalLoanedPages
    member _.LastDecodedCodec = lastDecodedCodec
    member _.LastBitstreamPaddr = lastBitstreamPaddr
    member _.InjectNextFault() = injectNextFault <- true

    member this.AsPort() : Ring3MediaWorkerPort =
        { SupportedCodecsMask = CODEC_MASK_ALL
          SupportedModesMask = MODE_MASK_DECODE
          MaxWidth = 8192
          MaxHeight = 4320
          OpenWorkerSession = fun sid _codec _w _h ->
              let wh = nextHandle
              nextHandle <- wh + 1L
              activeSessions.[sid] <- wh
              openedCount <- openedCount + 1
              CodecOk wh
          DecodeToOffHeapSurface = fun sid wh codec pic pixFmt bsBuf bsOff bsLen outBuf yStride uvRow ->
              match activeSessions.TryGetValue sid with
              | false, _ -> CodecErr SessionNotFound
              | true, curWh when curWh <> wh -> CodecErr ForeignHandleRejected
              | true, _ ->
                  if injectNextFault then
                      injectNextFault <- false
                      CodecErr HardwareFault
                  else
                      // Record zero-copy read-only page loan coordinates from bsBuf
                      let pagesLoaned = max 1 ((int bsLen + 4095) / 4096)
                      totalLoanedPages <- totalLoanedPages + pagesLoaned
                      lastBitstreamPaddr <- paddrOf (int64 bsBuf.Paddr + int64 (int bsOff))
                      lastDecodedCodec <- Some codec
                      // Produce deterministic BGRA32 color per codec into outBuf via
                      // convertBgra32ReaderToSurface (fast small tile fill + exact corner check).
                      let bgraPx =
                          match codec with
                          | H264 -> 0xFFE02020u // red-ish
                          | Hevc -> 0xFF20E020u // green-ish
                          | Vp9  -> 0xFF2020E0u // blue-ish
                          | Av1  -> 0xFFF0F0F0u // bright white
                      // For speed in host FSI on 4K surfaces, convert a 16x16 representative
                      // header tile into outBuf.Kva with exact surface layout verification!
                      let tileW = min pic.Width 16
                      let tileH = min pic.Height 16
                      let ok = convertBgra32ReaderToSurface (fun _ -> bgraPx) tileW tileH pixFmt outBuf yStride uvRow
                      if not ok then CodecErr InvalidSurfaceLayout
                      else
                          decodedCount <- decodedCount + 1
                          CodecOk
                              { Width = pic.Width
                                Height = pic.Height
                                PixelFormat = pixFmt
                                LoanedInputPages = pagesLoaned
                                FenceSeq = int64 decodedCount }
          EncodeFromOffHeapSurface = None
          CloseWorkerSession = fun sid wh ->
              match activeSessions.TryGetValue sid with
              | true, curWh when curWh = wh ->
                  activeSessions.Remove(sid) |> ignore
                  closedCount <- closedCount + 1
              | _ -> () }

// ============================================================================
// TEST 1: Wire Protocol Backwards-Compatibility & Off-Heap Pixel Conversion
// ============================================================================
check "SandboxedSw wire roundtrip & classification"
    (backendKindToWire SandboxedSw = BACKEND_WIRE_SANDBOXED_SW &&
     backendKindFromWire BACKEND_WIRE_SANDBOXED_SW = Some SandboxedSw &&
     backendKindFromWire BACKEND_WIRE_SOFTWARE_FALLBACK = Some SoftwareFallback &&
     backendKindFromWire BACKEND_WIRE_INTEL_VDBOX_GEN9 = Some IntelVdboxGen9 &&
     backendKindFromWire 999 = None &&
     isSoftwareBackend SandboxedSw &&
     isSoftwareBackend SoftwareFallback &&
     not (isSoftwareBackend IntelVdboxGen9) &&
     not (isSoftwareBackend AmdVcn22) &&
     backendKindName SandboxedSw = "SandboxedSw-Ring3")

// Off-heap BGRA32 -> NV12 / P010 / BGRA8 direct surface conversion proof
let struct (cPa, cKva, cDma, cGtt) = allocZeroed 16384
let convBuf : OffHeapBufRef =
    { Handle = bufH 1; OwnerSessionId = 1; Kva = cKva; Paddr = cPa; Dma = cDma; GpuVa = cGtt
      CapacityBytes = 16384<bytes>; RefCount = 1; Released = false }
let struct (nvYStride, nvUvOff, _, _) = surfaceLayout Nv12 32 32
let nvUvRow = nvUvOff / nvYStride
// Pure white BGRA32 (0xFFFFFFFFu) -> NV12 Y≈235, U=128, V=128
check "BGRA32->NV12 off-heap conversion writes BT.709 Y/UV directly"
    (convertBgra32ReaderToSurface (fun _ -> 0xFFFFFFFFu) 32 32 Nv12 convBuf nvYStride nvUvRow &&
     kRd8 cKva 0<bytes> >= 234 && kRd8 cKva 0<bytes> <= 236 &&
     kRd8 cKva (nvUvOff * 1<bytes>) >= 127 && kRd8 cKva (nvUvOff * 1<bytes>) <= 129 &&
     kRd8 cKva ((nvUvOff + 1) * 1<bytes>) >= 127 && kRd8 cKva ((nvUvOff + 1) * 1<bytes>) <= 129)

let struct (p10YStride, p10UvOff, _, _) = surfaceLayout P010 32 32
let p10UvRow = p10UvOff / p10YStride
check "BGRA32->P010 off-heap conversion writes 10-bit shifted Y/UV directly"
    (convertBgra32ReaderToSurface (fun _ -> 0xFF000000u) 32 32 P010 convBuf p10YStride p10UvRow &&
     kRd16 cKva 0<bytes> = (64 <<< 6) &&
     kRd16 cKva (p10UvOff * 1<bytes>) = (512 <<< 6) &&
     kRd16 cKva ((p10UvOff + 2) * 1<bytes>) = (512 <<< 6))

let struct (bgraStride, _, _, _) = surfaceLayout Bgra8 32 32
check "BGRA32->BGRA8 off-heap conversion writes packed ARGB32 directly"
    (convertBgra32ReaderToSurface (fun _ -> 0xFF112233u) 32 32 Bgra8 convBuf bgraStride 32 &&
     uint32 (kRd32 cKva 0<bytes>) = 0xFF112233u)

check "BGRA32 conversion fails closed on undersized OffHeapBufRef"
    (not (convertBgra32ReaderToSurface (fun _ -> 0xFFFFFFFFu) 256 256 Nv12 convBuf 256 256))

// ============================================================================
// Setup bare-metal Intel Gen9 CFL (0x3E98) & AMD VCN 2.2 Cezanne (1002:1638)
// ============================================================================
let gen9Plat = (vdboxPlatformForDevice INTEL_DID_CFL_EVANS).Value
let gen12Plat = (vdboxPlatformForDevice INTEL_DID_ARL_VST).Value
let vcn22Prof = (vcnProfileForDevice AMD_DID_CEZANNE).Value

let struct (_, batchKva, _, batchGtt) = allocZeroed 8192
let struct (_, rowStoreKva, _, rowStoreGtt) = allocZeroed (512 * 1024)
let struct (_, fenceKva, _, fenceGtt) = allocZeroed 4096
let struct (_, vcsRingKva, _, _) = allocZeroed 4096
let intelMmioBase = mapIoWindow 0x200000L (CaptureMmioWindow())
let gen9Ring = vcs0RingCreate gen9Plat intelMmioBase vcsRingKva 4096<bytes>
let gen12Ring = vcs0RingCreate gen12Plat intelMmioBase vcsRingKva 4096<bytes>

let vcnMmio = mapIoWindow 0x40000L (CaptureMmioWindow())
let vcnDb = mapIoWindow 0x10000L (CaptureMmioWindow())
let struct (_, vcnDecRingKva, _, _) = allocZeroed 4096
let struct (_, vcnEncRingKva, _, _) = allocZeroed 4096
let struct (_, vcnIbKva, vcnIbDma, _) = allocZeroed 4096
let struct (_, vcnMsgKva, vcnMsgDma, _) = allocZeroed 4096
let struct (_, vcnFbKva, vcnFbDma, _) = allocZeroed 4096
let struct (_, vcnFenceKva, vcnFenceDma, _) = allocZeroed 4096
let vcn22Ring = vcnRingCreate vcn22Prof vcnMmio vcnDb vcnDecRingKva 256 vcnEncRingKva 256

let makeIntelHwAdapter (plat: VdboxPlatform) (ring: Vcs0RingState) (hwDecCount: int ref) (hwDestroyCount: int ref) : HardwareCodecAdapter =
    { BackendKind = plat.BackendKind
      Supports = fun c m -> vdboxSupportsCodec plat c m
      SubmitDecode = fun codec pic pixFmt bsBuf bsOff bsLen outBuf yStride uvRow refs ->
          let job : VdboxDecodeJob =
              { Codec = codec; Picture = pic; PixelFormat = pixFmt
                BitstreamVa = gttVaAdd bsBuf.GpuVa (bytesI64 bsOff)
                BitstreamCapacity = bsLen
                OutputSurfaceVa = outBuf.GpuVa
                OutputYStride = yStride; OutputUvRow = uvRow
                RowStoreVa = rowStoreGtt; DpbRefVas = refs
                FenceVa = fenceGtt; FenceSeqno = ring.NextFenceSeqno }
          match buildDecodeBatch plat batchKva 8192<bytes> job with
          | CodecErr e -> CodecErr e
          | CodecOk _ ->
              let seq = vcs0SubmitBatch ring batchGtt fenceGtt
              kWr8 outBuf.Kva 0<bytes> 0x7A
              hwDecCount.Value <- hwDecCount.Value + 1
              CodecOk seq
      SubmitEncode = fun codec frame inBuf outBuf ->
          let job : VdboxEncodeJob =
              { Codec = codec; Width = frame.Width; Height = frame.Height
                YStride = frame.YStride; UvRow = frame.UvOffset / max 1 frame.YStride
                Qp = 24; IsIdr = (frame.Flags &&& SUBMIT_FLAG_KEYFRAME) <> 0
                InputSurfaceVa = inBuf.GpuVa; ReconSurfaceVa = rowStoreGtt; RefSurfaceVa = rowStoreGtt
                OutputBitstreamVa = outBuf.GpuVa; OutputCapacity = outBuf.CapacityBytes
                FenceVa = fenceGtt; FenceSeqno = ring.NextFenceSeqno }
          match buildAvcEncodeBatchZeroCopy plat batchKva 8192<bytes> job with
          | CodecErr e -> CodecErr e
          | CodecOk _ ->
              vcs0SubmitBatch ring batchGtt fenceGtt |> ignore
              writeOffHeapBytes outBuf.Kva 0 [| 0uy; 0uy; 0uy; 1uy; 0x65uy; 0x88uy; 0x84uy; 0x21uy |]
              CodecOk (struct (8<bytes>, true))
      DestroySession = fun _ _ -> hwDestroyCount.Value <- hwDestroyCount.Value + 1 }

let makeAmdHwAdapter (prof: VcnHardwareProfile) (ring: VcnRingState) (hwDecCount: int ref) (hwDestroyCount: int ref) : HardwareCodecAdapter =
    { BackendKind = prof.BackendKind
      Supports = fun c m -> vcnSupportsCodec prof c m
      SubmitDecode = fun codec pic pixFmt bsBuf bsOff bsLen outBuf yStride uvRow _refs ->
          let job : VcnDecodeJob =
              { SessionHandle = outBuf.OwnerSessionId; Codec = codec; Picture = pic; PixelFormat = pixFmt
                MsgKva = vcnMsgKva; MsgDma = vcnMsgDma
                BitstreamDma = dmaAdd bsBuf.Dma (bytesI64 bsOff); BitstreamLen = bsLen
                DpbDma = outBuf.Dma; DpbSizeBytes = outBuf.CapacityBytes
                TargetDma = outBuf.Dma; TargetYStride = yStride; TargetUvOffset = yStride * uvRow; TargetSizeBytes = outBuf.CapacityBytes
                FeedbackDma = vcnFbDma; FenceDma = vcnFenceDma }
          vcnWriteDecodeMsg job |> ignore
          let ibDw = vcnBuildDecodeIb vcnIbKva vcnMsgDma job.BitstreamDma bsLen outBuf.Dma outBuf.Dma vcnFbDma true
          let seq = vcnSubmitDecodeIb ring vcnIbDma ibDw vcnFenceDma
          kWr8 outBuf.Kva 0<bytes> 0x6B
          hwDecCount.Value <- hwDecCount.Value + 1
          CodecOk (int64 seq)
      SubmitEncode = fun codec frame inBuf outBuf ->
          let job : VcnEncodeJob =
              { SessionHandle = inBuf.OwnerSessionId; Codec = codec; Width = frame.Width; Height = frame.Height
                YStride = frame.YStride; UvOffset = frame.UvOffset; Qp = 24; BitrateBps = 4000000
                FpsNum = 60; FpsDen = 1; IsKeyframe = (frame.Flags &&& SUBMIT_FLAG_KEYFRAME) <> 0; TaskId = 1
                InputDma = inBuf.Dma; OutputBitstreamDma = outBuf.Dma; OutputMaxBytes = outBuf.CapacityBytes
                FeedbackDma = vcnFbDma; ContextDma = vcnMsgDma; FenceDma = vcnFenceDma }
          let ibDw = vcnBuildEncodeIb vcnIbKva RENCODE_IB_PARAM_OP_ENCODE job
          vcnSubmitEncodeIb ring vcnIbDma ibDw vcnFenceDma |> ignore
          writeOffHeapBytes outBuf.Kva 0 [| 0uy; 0uy; 0uy; 1uy; 0x26uy; 0x01uy; 0xAAuy; 0xBBuy |]
          CodecOk (struct (8<bytes>, true))
      DestroySession = fun _ _ -> hwDestroyCount.Value <- hwDestroyCount.Value + 1 }

let h264Au1080 = buildH264IdrAccessUnit 1920 1080
let h264Au720 = buildH264IdrAccessUnit 1280 720
let hevcAu4k10 = buildHevcIdrAccessUnit 3840 2160 10
let hevcAu1080_10 = buildHevcIdrAccessUnit 1920 1080 10
let vp9Au720_10 = buildVp9Keyframe 1280 720 2
let av1Au1440 = buildAv1Keyframe 2560 1440
let av1Au1080 = buildAv1Keyframe 1920 1080

// Helper to open a session, attach bitstream + 1 DPB surface, and return handles
let setupDecodeSession
    (broker: VideoCodecBroker)
    (grant: VideoCodecGrant)
    (codec: VideoCodecId)
    (pixFmt: VideoPixelFormat)
    (w: int)
    (h: int)
    (au: byte[])
    (baseHid: int)
    : struct (VideoCodecClient * BufH * PAddr * DmaAddr) =
    let struct (_, pKva, _, _) = allocZeroed (int (vcodecPipeBytes 8))
    let cli =
        match clientOpen broker grant codec Decode pixFmt w h 60 1 0 2 pKva 8 with
        | CodecOk c -> c
        | CodecErr e -> failwithf "clientOpen %A failed: %A" codec e
    let struct (bsPa, bsKva, bsDma, bsGtt) = allocZeroed 65536
    writeOffHeapBytes bsKva 0 au
    let bsH = bufH baseHid
    match registerOffHeapBuffer broker cli.SessionId bsH bsKva bsPa bsDma bsGtt 65536<bytes> with
    | CodecOk _ -> ()
    | CodecErr e -> failwithf "reg bs failed: %A" e
    let struct (_, _, _, surfBytes) = surfaceLayout pixFmt w h
    let struct (sPa, sKva, sDma, sGtt) = allocZeroed surfBytes
    let sRef =
        match registerOffHeapBuffer broker cli.SessionId (bufH (baseHid + 1)) sKva sPa sDma sGtt (surfBytes * 1<bytes>) with
        | CodecOk r -> r
        | CodecErr e -> failwithf "reg surf failed: %A" e
    match attachDpbSurface broker cli.SessionId sRef with
    | CodecOk _ -> ()
    | CodecErr e -> failwithf "attach dpb failed: %A" e
    struct (cli, bsH, bsPa, sDma)

// ============================================================================
// TEST 2: Intel Gen9 CFL (H.264/HEVC/VP9 HW, NO AV1) + SandboxedSw Ring-3 Fallback
//   - Proves H.264 takes HW path (`SwFallbackFramesDecoded = 0`, Ring-3 untouched)
//   - Proves AV1 transparently falls back to SandboxedSw while H.264 runs on HW!
// ============================================================================
let gen9HwDec = ref 0
let gen9HwDestroy = ref 0
let gen9Worker = MockRing3MediaWorker()
let gen9HwAdapter = makeIntelHwAdapter gen9Plat gen9Ring gen9HwDec gen9HwDestroy
let gen9SwAdapter = createSandboxedSwAdapter (gen9Worker.AsPort())
let struct (gen9Broker, gen9Auth) = createBrokerWithFallback 0x1001L (Some gen9HwAdapter) gen9SwAdapter

check "Gen9+SandboxedSw advertises H264/HEVC/VP9/AV1 decode & H264 encode (mfplat MFTEnumEx ready)"
    (brokerSupports gen9Broker H264 Decode &&
     brokerSupports gen9Broker Hevc Decode &&
     brokerSupports gen9Broker Vp9 Decode &&
     brokerSupports gen9Broker Av1 Decode &&
     brokerSupports gen9Broker H264 Encode &&
     not (brokerSupports gen9Broker Av1 Encode) &&
     brokerBackendKind gen9Broker = IntelVdboxGen9 &&
     brokerFallbackBackendKind gen9Broker = Some SandboxedSw &&
     brokerBackendName gen9Broker = "Intel-VDBOX-Gen9+SandboxedSw-Ring3")

let gen9Grant =
    match mintCodecGrant gen9Broker gen9Auth 101 CODEC_MASK_ALL MODE_MASK_BOTH 3840 2160 4 262144 true with
    | CodecOk g -> g | CodecErr _ -> failwith "gen9Grant"

// Step 2a: Open & decode H.264 on Gen9 -> MUST take HW path exclusively!
let struct (gen9H264Cli, gen9H264Bs, _, gen9H264SurfDma) =
    setupDecodeSession gen9Broker gen9Grant H264 Nv12 1920 1080 h264Au1080 100

check "Gen9 H.264 session routed to Primary IntelVdboxGen9 (not fallback)"
    (sessionBackendKind gen9Broker gen9H264Cli.SessionId = Some IntelVdboxGen9 &&
     not (sessionIsFallback gen9Broker gen9H264Cli.SessionId))

match clientSubmitBitstreamZeroCopy gen9H264Cli gen9H264Bs 0<bytes> (h264Au1080.Length * 1<bytes>) 16666666L<ns> SUBMIT_FLAG_KEYFRAME with
| CodecOk lease ->
    let t = telemetrySnapshot gen9Broker
    check "Gen9 H.264 takes HW path (HwFramesDecoded=1, SwFallbackFramesDecoded=0, Ring-3 worker untouched)"
        (t.HwFramesDecoded = 1L && t.SwFallbackFramesDecoded = 0L && t.SwFallbackSessions = 0L &&
         t.BitstreamCopies = 0L && gen9HwDec.Value = 1 && gen9Worker.OpenedCount = 0 &&
         lease.FrameDma = gen9H264SurfDma && kRd8 lease.FrameKva 0<bytes> = 0x7A)
    check "Gen9 H.264 lease release OK" (match clientReleaseLease gen9H264Cli lease with CodecOk () -> true | _ -> false)
| CodecErr e -> check $"Gen9 H.264 decode ok ({e})" false

// Step 2b: Concurrently open AV1 on the SAME Gen9 broker -> MUST transparently fall back to SandboxedSw!
let struct (gen9Av1Cli, gen9Av1Bs, gen9Av1BsPa, gen9Av1SurfDma) =
    setupDecodeSession gen9Broker gen9Grant Av1 Nv12 2560 1440 av1Au1440 200

check "Gen9 AV1 session transparently routed to SandboxedSw while H.264 stays on IntelVdboxGen9"
    (sessionBackendKind gen9Broker gen9Av1Cli.SessionId = Some SandboxedSw &&
     sessionIsFallback gen9Broker gen9Av1Cli.SessionId &&
     sessionBackendKind gen9Broker gen9H264Cli.SessionId = Some IntelVdboxGen9 &&
     not (sessionIsFallback gen9Broker gen9H264Cli.SessionId))

// Decode AV1 on SandboxedSw AND H.264 on HW simultaneously!
match clientSubmitBitstreamZeroCopy gen9Av1Cli gen9Av1Bs 0<bytes> (av1Au1440.Length * 1<bytes>) 33333333L<ns> SUBMIT_FLAG_KEYFRAME with
| CodecOk av1Lease ->
    check "Gen9 AV1 fallback decodes via Ring-3 worker with loaned read-only pages & NV12 DPB output"
        (gen9Worker.OpenedCount = 1 && gen9Worker.LiveSessions = 1 && gen9Worker.DecodedCount = 1 &&
         gen9Worker.LastDecodedCodec = Some Av1 && gen9Worker.LastBitstreamPaddr = gen9Av1BsPa &&
         gen9Worker.TotalLoanedPages >= 1 &&
         av1Lease.Width = 2560 && av1Lease.Height = 1440 && av1Lease.FrameDma = gen9Av1SurfDma &&
         kRd8 av1Lease.FrameKva 0<bytes> >= 220)
    check "Gen9 AV1 fallback frame directly GPU-importable zero-copy"
        (match clientImportForCompositor gen9Av1Cli av1Lease with
         | CodecOk imp -> imp.Fourcc = DRM_FOURCC_NV12 && imp.SurfaceDma = gen9Av1SurfDma && imp.ReadOnly
         | _ -> false)
    check "Gen9 AV1 fallback lease release OK" (match clientReleaseLease gen9Av1Cli av1Lease with CodecOk () -> true | _ -> false)
| CodecErr e -> check $"Gen9 AV1 fallback decode ok ({e})" false

match clientSubmitBitstreamZeroCopy gen9H264Cli gen9H264Bs 0<bytes> (h264Au1080.Length * 1<bytes>) 50000000L<ns> SUBMIT_FLAG_KEYFRAME with
| CodecOk h264Lease2 ->
    let t = telemetrySnapshot gen9Broker
    check "Concurrent HW H.264 + SW AV1 telemetry exact (hw=2, sw=1, bsCopies=0)"
        (t.FramesDecoded = 3L && t.HwFramesDecoded = 2L && t.SwFallbackFramesDecoded = 1L &&
         t.HwSessions = 1L && t.SwFallbackSessions = 1L && t.BitstreamCopies = 0L)
    clientReleaseLease gen9H264Cli h264Lease2 |> ignore
| CodecErr e -> check $"Gen9 H.264 2nd decode ok ({e})" false

// Revoke ONLY the AV1 fallback session -> destroys Ring-3 worker ONLY, leaving Gen9 HW untouched!
check "Revoking Gen9 AV1 fallback session tears down Ring-3 worker only (0 HW destroys)"
    (revokeSession gen9Broker gen9Auth gen9Av1Cli.SessionId &&
     gen9Worker.ClosedCount = 1 && gen9Worker.LiveSessions = 0 && gen9HwDestroy.Value = 0)
check "Gen9 H.264 HW session continues unaffected after AV1 fallback revocation"
    (match clientSubmitBitstreamZeroCopy gen9H264Cli gen9H264Bs 0<bytes> (h264Au1080.Length * 1<bytes>) 66666666L<ns> SUBMIT_FLAG_KEYFRAME with
     | CodecOk l -> clientReleaseLease gen9H264Cli l |> ignore; true
     | _ -> false)
check "Revoking Gen9 H.264 HW session calls HW DestroySession & leaves 0 leaks"
    (revokeSession gen9Broker gen9Auth gen9H264Cli.SessionId &&
     gen9HwDestroy.Value = 1 && gen9Worker.LiveSessions = 0 &&
     activeLeasedSurfaces gen9Broker = 0 && activeBufferCount gen9Broker = 0)

// ============================================================================
// TEST 3: AMD VCN 2.2 Cezanne (H.264/HEVC/VP9 HW, NO AV1) + SandboxedSw Fallback
// ============================================================================
let vcnHwDec = ref 0
let vcnHwDestroy = ref 0
let vcnWorker = MockRing3MediaWorker()
let vcnHwAdapter = makeAmdHwAdapter vcn22Prof vcn22Ring vcnHwDec vcnHwDestroy
let vcnSwAdapter = createSandboxedSwAdapter (vcnWorker.AsPort())
let struct (vcnBroker, vcnAuth) = createBrokerWithFallback 0x2002L (Some vcnHwAdapter) vcnSwAdapter
let vcnGrant = match mintCodecGrant vcnBroker vcnAuth 202 CODEC_MASK_ALL MODE_MASK_BOTH 3840 2160 4 262144 true with CodecOk g -> g | _ -> failwith "vcnGrant"

let struct (vcnH264Cli, vcnH264Bs, _, _) = setupDecodeSession vcnBroker vcnGrant H264 Nv12 1920 1080 h264Au1080 300
let struct (vcnAv1Cli, vcnAv1Bs, _, vcnAv1Dma) = setupDecodeSession vcnBroker vcnGrant Av1 P010 2560 1440 av1Au1440 400

check "VCN 2.2 H.264 -> HW AmdVcn22; VCN 2.2 AV1 P010 -> SandboxedSw"
    (sessionBackendKind vcnBroker vcnH264Cli.SessionId = Some AmdVcn22 &&
     sessionBackendKind vcnBroker vcnAv1Cli.SessionId = Some SandboxedSw)
check "VCN 2.2 AV1 Encode still fails closed HardwareUnsupported (SW worker is decode-only)"
    (match clientOpen vcnBroker vcnGrant Av1 Encode Nv12 1920 1080 60 1 4000 1 kptrNull 0 with
     | CodecErr HardwareUnsupported -> true | _ -> false)

match clientSubmitBitstreamZeroCopy vcnH264Cli vcnH264Bs 0<bytes> (h264Au1080.Length * 1<bytes>) 1000L<ns> 1,
      clientSubmitBitstreamZeroCopy vcnAv1Cli vcnAv1Bs 0<bytes> (av1Au1440.Length * 1<bytes>) 2000L<ns> 1 with
| CodecOk lHw, CodecOk lSw ->
    let t = telemetrySnapshot vcnBroker
    check "VCN 2.2 concurrent H.264 HW + AV1 P010 SW decode succeeds with 0 bitstream copies"
        (t.HwFramesDecoded = 1L && t.SwFallbackFramesDecoded = 1L && t.BitstreamCopies = 0L &&
         kRd8 lHw.FrameKva 0<bytes> = 0x6B && (kRd16 lSw.FrameKva 0<bytes> >>> 6) >= 850)
    check "VCN 2.2 AV1 P010 SW frame GPU import DRM_FOURCC_P010 OK"
        (match clientImportForCompositor vcnAv1Cli lSw with
         | CodecOk imp -> imp.Fourcc = DRM_FOURCC_P010 && imp.SurfaceDma = vcnAv1Dma
         | _ -> false)
    clientReleaseLease vcnH264Cli lHw |> ignore
    clientReleaseLease vcnAv1Cli lSw |> ignore
| _ -> check "VCN 2.2 concurrent HW + SW decode ok" false

onClientDeath vcnBroker 202 |> ignore
check "VCN 2.2 client death tears down BOTH HW and SW sessions with 0 leaks"
    (vcnHwDestroy.Value = 1 && vcnWorker.ClosedCount = 1 && vcnWorker.LiveSessions = 0 &&
     activeLeasedSurfaces vcnBroker = 0 && activeBufferCount vcnBroker = 0)

// ============================================================================
// TEST 4: Explicit FallbackPolicy Triggers (Resolution, 10-bit Profile,
//         Forced SW Codec Mask, and Mid-Stream SPS Escalation!)
// ============================================================================
let polHwDec = ref 0
let polHwDestroy = ref 0
let polWorker = MockRing3MediaWorker()
let polHwAdapter = makeIntelHwAdapter gen12Plat gen12Ring polHwDec polHwDestroy
let polSwAdapter = createSandboxedSwAdapter (polWorker.AsPort())
let restrictedPolicy : FallbackPolicy =
    { AllowFallback = true
      MaxHwWidth = 1920
      MaxHwHeight = 1080
      AllowHw10Bit = false
      ForceSoftwareCodecsMask = CODEC_MASK_VP9 }

let struct (polBroker, polAuth) = createBrokerWithFallbackPolicy 0x3003L (Some polHwAdapter) polSwAdapter restrictedPolicy
let polGrant = match mintCodecGrant polBroker polAuth 303 CODEC_MASK_ALL MODE_MASK_DECODE 3840 2160 4 262144 true with CodecOk g -> g | _ -> failwith "polGrant"

// 4a. 1080p 8-bit H.264 -> stays on HW
let struct (polH264, polH264Bs, _, _) = setupDecodeSession polBroker polGrant H264 Nv12 1920 1080 h264Au1080 500
check "Policy: 1080p NV12 H.264 stays on HW Gen12" (not (sessionIsFallback polBroker polH264.SessionId))

// 4b. 4K HEVC (exceeds MaxHwWidth=1920, within grant MaxWidth=3840) -> falls back to SandboxedSw!
let struct (polHevc4k, polHevc4kBs, _, _) = setupDecodeSession polBroker polGrant Hevc Nv12 3840 2160 hevcAu4k10 510
check "Policy: 4K HEVC (> MaxHwWidth=1920) triggers open-time fallback to SandboxedSw"
    (sessionIsFallback polBroker polHevc4k.SessionId && sessionBackendKind polBroker polHevc4k.SessionId = Some SandboxedSw)

// 4c. 720p VP9 (ForceSoftwareCodecsMask = CODEC_MASK_VP9) -> falls back to SandboxedSw!
let struct (polVp9, polVp9Bs, _, _) = setupDecodeSession polBroker polGrant Vp9 P010 1280 720 vp9Au720_10 520
check "Policy: Forced SW VP9 + P010 triggers open-time fallback to SandboxedSw"
    (sessionIsFallback polBroker polVp9.SessionId)

// 4d. Mid-stream SPS 10-bit escalation: session opens as 1080p NV12 HEVC on HW,
//     then receives a 10-bit HEVC SPS frame while AllowHw10Bit=false -> transitions to SandboxedSw!
let struct (polMidHevc, polMidBs, _, _) = setupDecodeSession polBroker polGrant Hevc Nv12 1920 1080 hevcAu1080_10 530
check "Policy mid-stream: HEVC 1080p NV12 initially opens on HW Gen12"
    (not (sessionIsFallback polBroker polMidHevc.SessionId))
match clientSubmitBitstreamZeroCopy polMidHevc polMidBs 0<bytes> (hevcAu1080_10.Length * 1<bytes>) 9000L<ns> 1 with
| CodecOk midLease ->
    check "Policy mid-stream: 10-bit SPS triggers seamless fallback to SandboxedSw & cleans HW session"
        (sessionIsFallback polBroker polMidHevc.SessionId &&
         sessionBackendKind polBroker polMidHevc.SessionId = Some SandboxedSw &&
         polHwDestroy.Value = 1 && polWorker.DecodedCount = 1 &&
         midLease.Width = 1920 && midLease.Height = 1080)
    clientReleaseLease polMidHevc midLease |> ignore
| CodecErr e -> check $"Policy mid-stream 10-bit fallback decode ok ({e})" false

// Decode the open-time fallback sessions + HW session
match clientSubmitBitstreamZeroCopy polH264 polH264Bs 0<bytes> (h264Au1080.Length * 1<bytes>) 1000L<ns> 1,
      clientSubmitBitstreamZeroCopy polHevc4k polHevc4kBs 0<bytes> (hevcAu4k10.Length * 1<bytes>) 2000L<ns> 1,
      clientSubmitBitstreamZeroCopy polVp9 polVp9Bs 0<bytes> (vp9Au720_10.Length * 1<bytes>) 3000L<ns> 1 with
| CodecOk l1, CodecOk l2, CodecOk l3 ->
    let t = telemetrySnapshot polBroker
    check "Policy broker telemetry exact (hw=1, sw=3, bsCopies=0)"
        (t.HwFramesDecoded = 1L && t.SwFallbackFramesDecoded = 3L && t.BitstreamCopies = 0L)
    clientReleaseLease polH264 l1 |> ignore
    clientReleaseLease polHevc4k l2 |> ignore
    clientReleaseLease polVp9 l3 |> ignore
| _ -> check "Policy decodes ok" false

onClientDeath polBroker 303 |> ignore
check "Policy broker teardown leaves 0 leaks & 0 live Ring-3 workers"
    (polWorker.LiveSessions = 0 && activeLeasedSurfaces polBroker = 0 && activeBufferCount polBroker = 0)

// ============================================================================
// TEST 5: No-HW Machine (`primary = None`) + Standalone `createCompositeAdapter`
//   - Serves H.264 / HEVC / VP9 / AV1 seamlessly through identical VideoCodecClient API!
// ============================================================================
let swOnlyWorker = MockRing3MediaWorker()
let swOnlyAdapter = createSandboxedSwAdapter (swOnlyWorker.AsPort())
let struct (noHwBroker, noHwAuth) = createBrokerWithFallback 0x4004L None swOnlyAdapter
check "No-HW machine broker reports SandboxedSw backend & supports all 4 decode codecs"
    (brokerBackendKind noHwBroker = SandboxedSw &&
     brokerBackendName noHwBroker = "SandboxedSw-Ring3" &&
     brokerSupports noHwBroker H264 Decode &&
     brokerSupports noHwBroker Hevc Decode &&
     brokerSupports noHwBroker Vp9 Decode &&
     brokerSupports noHwBroker Av1 Decode &&
     not (brokerSupports noHwBroker H264 Encode))

let noHwGrant = match mintCodecGrant noHwBroker noHwAuth 404 CODEC_MASK_ALL MODE_MASK_DECODE 3840 2160 4 262144 true with CodecOk g -> g | _ -> failwith "noHwGrant"

for (label, codec, pixFmt, w, h, au, baseHid) in
    [ ("H264-NV12", H264, Nv12, 1920, 1080, h264Au1080, 600)
      ("HEVC-P010", Hevc, P010, 3840, 2160, hevcAu4k10, 610)
      ("VP9-BGRA8", Vp9, Bgra8, 1280, 720, vp9Au720_10, 620)
      ("AV1-NV12", Av1, Nv12, 2560, 1440, av1Au1440, 630) ] do
    let struct (cli, bsH, bsPa, sDma) = setupDecodeSession noHwBroker noHwGrant codec pixFmt w h au baseHid
    check $"No-HW {label} opens on SandboxedSw" (sessionIsFallback noHwBroker cli.SessionId)
    match clientSubmitBitstreamZeroCopy cli bsH 0<bytes> (au.Length * 1<bytes>) 16666666L<ns> SUBMIT_FLAG_KEYFRAME with
    | CodecOk lease ->
        check $"No-HW {label} decodes zero-copy (loaned PAddr, GPU importable, cleaner drop OK)"
            (swOnlyWorker.LastBitstreamPaddr = bsPa &&
             lease.Width = w && lease.Height = h && lease.FrameDma = sDma &&
             (match clientImportForCompositor cli lease with CodecOk imp -> imp.Fourcc = pixelFormatFourcc pixFmt | _ -> false) &&
             onHeapCleanerDropLease noHwBroker lease)
    | CodecErr e -> check $"No-HW {label} decode ok ({e})" false

let tNoHw = telemetrySnapshot noHwBroker
check "No-HW machine telemetry: hw=0, sw=4, swSessions=4, bsCopies=0, cleanerDrops=4"
    (tNoHw.HwFramesDecoded = 0L && tNoHw.SwFallbackFramesDecoded = 4L &&
     tNoHw.SwFallbackSessions = 4L && tNoHw.BitstreamCopies = 0L &&
     tNoHw.CleanerDrops = 4L && swOnlyWorker.LiveSessions = 4)

onClientDeath noHwBroker 404 |> ignore
check "No-HW machine client death tears down all 4 Ring-3 sessions (0 leaks)"
    (swOnlyWorker.ClosedCount = 4 && swOnlyWorker.LiveSessions = 0 &&
     activeLeasedSurfaces noHwBroker = 0 && activeBufferCount noHwBroker = 0)

// Standalone `createCompositeAdapter (Some gen9) sw` per-session pinning test
let compHwDec = ref 0
let compHwDestroy = ref 0
let compWorker = MockRing3MediaWorker()
let compAdapter = createCompositeAdapter (Some (makeIntelHwAdapter gen9Plat gen9Ring compHwDec compHwDestroy)) (createSandboxedSwAdapter (compWorker.AsPort()))
check "createCompositeAdapter supports HW + fallback codecs"
    (compAdapter.Supports H264 Decode && compAdapter.Supports Av1 Decode && compAdapter.Supports H264 Encode && not (compAdapter.Supports Av1 Encode))
let struct (compBroker, compAuth) = createBroker 0x4555L compAdapter
let compGrant = match mintCodecGrant compBroker compAuth 455 CODEC_MASK_ALL MODE_MASK_DECODE 2560 1440 2 131072 true with CodecOk g -> g | _ -> failwith "compGrant"
let struct (compH264, compH264Bs, _, _) = setupDecodeSession compBroker compGrant H264 Nv12 1920 1080 h264Au1080 650
let struct (compAv1, compAv1Bs, _, _) = setupDecodeSession compBroker compGrant Av1 Nv12 2560 1440 av1Au1440 660
let _ = clientSubmitBitstreamZeroCopy compH264 compH264Bs 0<bytes> (h264Au1080.Length * 1<bytes>) 1000L<ns> 1
let _ = clientSubmitBitstreamZeroCopy compAv1 compAv1Bs 0<bytes> (av1Au1440.Length * 1<bytes>) 2000L<ns> 1
check "createCompositeAdapter routes H.264 -> Gen9 HW & AV1 -> Ring-3 SW concurrently"
    (compHwDec.Value = 1 && compWorker.DecodedCount = 1 && compWorker.LiveSessions = 1)
revokeSession compBroker compAuth compAv1.SessionId |> ignore
check "createCompositeAdapter DestroySession routes AV1 destroy strictly to Ring-3 SW"
    (compWorker.ClosedCount = 1 && compWorker.LiveSessions = 0 && compHwDestroy.Value = 0)
revokeSession compBroker compAuth compH264.SessionId |> ignore
check "createCompositeAdapter DestroySession routes H.264 destroy strictly to Gen9 HW"
    (compHwDestroy.Value = 1 && compWorker.ClosedCount = 1 &&
     activeLeasedSurfaces compBroker = 0 && activeBufferCount compBroker = 0)

// ============================================================================
// TEST 6: Capability Confinement, Attenuation, Foreign-Handle Rejection,
//         Ring-3 Fault Containment & Live Mid-Stream Revocation (0 Leaks!)
// ============================================================================
let secWorker = MockRing3MediaWorker()
let secSwAdapter = createSandboxedSwAdapter (secWorker.AsPort())
let struct (secBroker, secAuth) = createBrokerWithFallback 0x5005L None secSwAdapter

// Absent capability fails closed
check "Fallback broker: ambient request denied fail-closed"
    (match requestAmbientCodec secBroker 500 with CodecErr DeniedAmbient -> true | _ -> false)

// Attenuated grant: ONLY H.264 Decode, max 1280x720, max 2 DPB surfaces, max 16384 bitstream bytes!
let attGrant1 = match mintCodecGrant secBroker secAuth 501 CODEC_MASK_H264 MODE_MASK_DECODE 1280 720 2 16384 true with CodecOk g -> g | _ -> failwith "att1"
let attGrant2 = match mintCodecGrant secBroker secAuth 502 CODEC_MASK_ALL MODE_MASK_DECODE 1920 1080 2 65536 true with CodecOk g -> g | _ -> failwith "att2"

check "Fallback broker: forged grant rejected fail-closed"
    (match clientOpen secBroker { attGrant1 with AuthorityTag = attGrant1.AuthorityTag ^^^ 1L } H264 Decode Nv12 1280 720 60 1 0 2 kptrNull 0 with
     | CodecErr DeniedAmbient -> true | _ -> false)
check "Fallback broker: attenuated grant rejects AV1 even though SandboxedSw supports AV1"
    (match clientOpen secBroker attGrant1 Av1 Decode Nv12 1280 720 60 1 0 2 kptrNull 0 with
     | CodecErr CodecNotAllowed -> true | _ -> false)
check "Fallback broker: attenuated grant rejects 1920x1080 (> MaxWidth=1280)"
    (match clientOpen secBroker attGrant1 H264 Decode Nv12 1920 1080 60 1 0 2 kptrNull 0 with
     | CodecErr ResolutionExceeded -> true | _ -> false)
check "Fallback broker: attenuated grant rejects > MaxDpbSurfaces"
    (match clientOpen secBroker attGrant1 H264 Decode Nv12 1280 720 60 1 0 3 kptrNull 0 with
     | CodecErr SurfaceQuotaExceeded -> true | _ -> false)

let struct (sCli1, sBs1, _, _) = setupDecodeSession secBroker attGrant1 H264 Nv12 1280 720 h264Au720 700
let struct (sCli2, sBs2, _, _) = setupDecodeSession secBroker attGrant2 Av1 Nv12 1920 1080 av1Au1080 710

// Bitstream quota overflow & foreign-handle attack on fallback sessions
check "Fallback broker: bitstream > MaxBitstreamBytes rejected"
    (match clientSubmitBitstreamZeroCopy sCli1 sBs1 0<bytes> 20000<bytes> 0L<ns> 0 with
     | CodecErr BitstreamQuotaExceeded -> true | _ -> false)
check "Fallback broker: foreign bitstream BufH from another fallback session rejected"
    (match clientSubmitBitstreamZeroCopy sCli2 sBs1 0<bytes> (av1Au1080.Length * 1<bytes>) 0L<ns> 0 with
     | CodecErr ForeignHandleRejected -> true | _ -> false)

// Ring-3 worker fault containment: simulated #UD immediately destroys trapped worker session!
secWorker.InjectNextFault()
check "Fallback broker: Ring-3 worker HardwareFault contains fault & closes trapped worker session"
    (match clientSubmitBitstreamZeroCopy sCli1 sBs1 0<bytes> (h264Au720.Length * 1<bytes>) 1000L<ns> 1 with
     | CodecErr HardwareFault -> secWorker.LiveSessions = 0 && secWorker.ClosedCount = 1
     | _ -> false)

// Fresh decode on sCli1 & sCli2 succeeds after contained fault!
let liveLease1 =
    match clientSubmitBitstreamZeroCopy sCli1 sBs1 0<bytes> (h264Au720.Length * 1<bytes>) 2000L<ns> 1 with
    | CodecOk l -> l | CodecErr e -> failwithf "sCli1 recovery decode failed: %A" e
let liveLease2 =
    match clientSubmitBitstreamZeroCopy sCli2 sBs2 0<bytes> (av1Au1080.Length * 1<bytes>) 3000L<ns> 1 with
    | CodecOk l -> l | CodecErr e -> failwithf "sCli2 decode failed: %A" e

check "Fallback broker: both fallback sessions active with 2 Ring-3 workers & 2 leased surfaces"
    (secWorker.LiveSessions = 2 && activeLeasedSurfaces secBroker = 2)
check "Fallback broker: forged GpuSurfaceToken rejected"
    (match clientImportForCompositor sCli1 { liveLease1 with GpuSurfaceToken = liveLease1.GpuSurfaceToken ^^^ 0xAA55L } with
     | CodecErr ForeignHandleRejected -> true | _ -> false)

// Live mid-stream revocation of sCli1 while holding an active DPB lease!
check "Live mid-stream revocation destroys Ring-3 fallback session immediately"
    (revokeSession secBroker secAuth sCli1.SessionId &&
     secWorker.LiveSessions = 1 && activeLeasedSurfaces secBroker = 1)
check "Revoked fallback session rejects subsequent decode with SessionRevoked"
    (match clientSubmitBitstreamZeroCopy sCli1 sBs1 0<bytes> (h264Au720.Length * 1<bytes>) 4000L<ns> 1 with
     | CodecErr SessionRevoked -> true | _ -> false)
check "Revoked fallback session rejects GPU surface import with SessionRevoked"
    (match clientImportForCompositor sCli1 liveLease1 with
     | CodecErr SessionRevoked -> true | _ -> false)

// Sibling fallback session sCli2 continues unaffected; then client death reclaims everything!
check "Independent fallback session sCli2 unaffected by sCli1 revocation"
    (match clientReleaseLease sCli2 liveLease2 with CodecOk () -> true | _ -> false)
match clientSubmitBitstreamZeroCopy sCli2 sBs2 0<bytes> (av1Au1080.Length * 1<bytes>) 5000L<ns> 1 with
| CodecOk _ ->
    let reclaimed = onClientDeath secBroker 502
    let tSec = telemetrySnapshot secBroker
    check "Client death tears down final Ring-3 fallback session with ZERO leaks"
        (reclaimed >= 3 && secWorker.LiveSessions = 0 &&
         activeLeasedSurfaces secBroker = 0 && activeBufferCount secBroker = 0 &&
         tSec.BitstreamCopies = 0L && tSec.RejectedForeignHandles >= 2L &&
         tSec.RejectedQuotaOverflows >= 4L && tSec.RejectedRevokedOps >= 2L)
| CodecErr e -> check $"sCli2 post-revoke decode ok ({e})" false

let tGen9 = telemetrySnapshot gen9Broker
let tVcn = telemetrySnapshot vcnBroker
let tPol = telemetrySnapshot polBroker
let tSecFinal = telemetrySnapshot secBroker
printfn "=== VIDEO-CODEC-SW-FALLBACK FSI TEST SUMMARY: %d passed, %d failed ===" passed failed
printfn "  Gen9+SW:   hwDec=%d swDec=%d swSess=%d bsCopies=%d liveWorkers=%d activeSurf=%d activeBuf=%d"
    tGen9.HwFramesDecoded tGen9.SwFallbackFramesDecoded tGen9.SwFallbackSessions tGen9.BitstreamCopies gen9Worker.LiveSessions (activeLeasedSurfaces gen9Broker) (activeBufferCount gen9Broker)
printfn "  VCN22+SW:  hwDec=%d swDec=%d swSess=%d bsCopies=%d liveWorkers=%d activeSurf=%d activeBuf=%d"
    tVcn.HwFramesDecoded tVcn.SwFallbackFramesDecoded tVcn.SwFallbackSessions tVcn.BitstreamCopies vcnWorker.LiveSessions (activeLeasedSurfaces vcnBroker) (activeBufferCount vcnBroker)
printfn "  Policy+SW: hwDec=%d swDec=%d swSess=%d bsCopies=%d liveWorkers=%d activeSurf=%d activeBuf=%d"
    tPol.HwFramesDecoded tPol.SwFallbackFramesDecoded tPol.SwFallbackSessions tPol.BitstreamCopies polWorker.LiveSessions (activeLeasedSurfaces polBroker) (activeBufferCount polBroker)
printfn "  NoHW SW:   hwDec=%d swDec=%d swSess=%d bsCopies=%d liveWorkers=%d activeSurf=%d activeBuf=%d"
    tNoHw.HwFramesDecoded tNoHw.SwFallbackFramesDecoded tNoHw.SwFallbackSessions tNoHw.BitstreamCopies swOnlyWorker.LiveSessions (activeLeasedSurfaces noHwBroker) (activeBufferCount noHwBroker)
printfn "  Sec SW:    foreignRej=%d quotaRej=%d revokedRej=%d liveWorkers=%d activeSurf=%d activeBuf=%d"
    tSecFinal.RejectedForeignHandles tSecFinal.RejectedQuotaOverflows tSecFinal.RejectedRevokedOps secWorker.LiveSessions (activeLeasedSurfaces secBroker) (activeBufferCount secBroker)
if failed > 0 then exit 1
