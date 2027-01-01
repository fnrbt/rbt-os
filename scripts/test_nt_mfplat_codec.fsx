// dotnet fsi -d:HOST_TEST scripts/test_nt_mfplat_codec.fsx
// End-to-end verification of Stream NT-MFPLAT-CODEC:
//   Pure-F# Media Foundation (`mfplat.dll` / `mf.dll` / `mfreadwrite.dll`)
//   inside `rbt_nt.dll`, backed zero-copy by Wave M6 `VideoCodec/1`:
//     - Bare-metal Intel VDBOX Gen12 Xe-LPG (Arrow Lake 0x7D67: MFX/HCP/AVP/VDEnc)
//     - Bare-metal AMD VCN 3.0 (Navi 22 1002:73DF: Decode + Encode + BAR2 doorbells)
//   Proving:
//     1. Full MFStartup -> MFCreateDXGIDeviceManager -> MFTEnumEx -> IMFActivate ->
//        IMFTransform -> SetInputType/SetOutputType -> ProcessMessage(SET_D3D_MANAGER) ->
//        ProcessInput -> ProcessOutput -> IMFDXGIBuffer -> d3d11.dll ID3D11Texture2D!
//     2. bsCopies = 0, pxCopies = 0 across H.264, HEVC 10-bit P010, VP9, AV1 decode
//        AND H.264, HEVC encode on BOTH Intel VDBOX (0x7D67) and AMD VCN 3.0 (1002:73DF).
//     3. Fail-closed capability security:
//        - Absent VideoCodec/1 cap -> MFTEnumEx returns 0 hardware MFTs cleanly.
//        - Attenuated grant -> enumerates only permitted codecs/modes.
//        - Live mid-stream revocation -> ProcessInput/ProcessOutput return
//          MF_E_HW_MFT_FAILED_START_STREAMING (0xC00D3704) and release 100% of
//          surfaces & off-heap buffers (activeSurfaces = 0, activeBufs = 0).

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
#load "../user/environments/nt/providers/EnvBuf.fs"
#load "../user/environments/nt/providers/D3dNativeMem.fs"
#load "../user/environments/nt/providers/GpuIr.fs"
#load "../user/environments/nt/providers/DxbcReader.fs"
#load "../user/environments/nt/providers/GpuSwRaster.fs"
#load "../user/environments/nt/providers/Dxgi.fs"
#load "../user/environments/nt/providers/D3d11.fs"
#load "../user/environments/nt/providers/NtMfPlat.fs"

open System
open System.Runtime.InteropServices
open HostLayer
open VideoCodecWire
open IntelVdboxDecode
open AmdVcnCodec
open VideoCodecSvc
open Rbt.Nt.D3dNativeMem
open Rbt.Nt.D3d11
open Rbt.Nt.MfPlat

let mutable passed = 0
let mutable failed = 0

let check (name: string) (cond: bool) =
    if cond then passed <- passed + 1
    else
        failed <- failed + 1
        printfn "FAIL: %s" name

// ---- Off-heap allocation & real bitstream builders -------------------------

let kptrRaw (k: KPtr) : int64 = int64 k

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

let allocNativeBuf (bytes: int) : int64 =
    let p = int64 (Marshal.AllocHGlobal(nativeint bytes))
    zeroMem p (int64 bytes)
    p

let writeGuidBuf (g: int64 * int64) : int64 =
    let p = allocNativeBuf 16
    writeGuidTo p g
    p

let writeMftTypeInfo (major: int64 * int64) (sub: int64 * int64) : int64 =
    let p = allocNativeBuf 32
    writeGuidTo p major
    writeGuidTo (p + 16L) sub
    p

let packSize64 (w: int) (h: int) : uint64 =
    ((uint64 (uint32 w)) <<< 32) ||| (uint64 (uint32 h))

type TestBitPacker() =
    let bytes = ResizeArray<byte>()
    let mutable cur = 0
    let mutable bits = 0
    member _.WriteBits(v: int, n: int) =
        for i = n - 1 downto 0 do
            cur <- (cur <<< 1) ||| ((v >>> i) &&& 1)
            bits <- bits + 1
            if bits = 8 then
                bytes.Add(byte cur); cur <- 0; bits <- 0
    member this.WriteUE(v: int) =
        let code = v + 1
        let mutable len = 0
        let mutable t = code
        while t > 0 do len <- len + 1; t <- t >>> 1
        if len > 1 then this.WriteBits(0, len - 1)
        this.WriteBits(code, len)
    member this.WriteSE(v: int) =
        this.WriteUE(if v <= 0 then -2 * v else 2 * v - 1)
    member _.ToBytes() =
        if bits > 0 then bytes.Add(byte (cur <<< (8 - bits))); cur <- 0; bits <- 0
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
    sl.WriteUE(0); sl.WriteUE(7); sl.WriteUE(0); sl.WriteBits(0, 4); sl.WriteUE(1); sl.WriteSE(2); sl.WriteBits(0xAB, 8)

    let out = ResizeArray<byte>()
    let emitNal (hdr: byte) (rbsp: byte[]) =
        out.AddRange([| 0uy; 0uy; 0uy; 1uy; hdr |])
        let mutable zeros = 0
        for b in rbsp do
            if zeros = 2 && b <= 3uy then out.Add(3uy); zeros <- 0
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

// ---- Simulated MMIO Window & Hardware Adapters (Intel 0x7D67 + AMD 1002:73DF)

type CaptureMmioWindow() =
    let regs = System.Collections.Generic.Dictionary<int64, int>()
    let mutable writes = 0
    let mutable lastOff = -1L
    let mutable lastVal = 0
    member _.WriteCount = writes
    member _.LastOffset = lastOff
    member _.LastValue = lastVal
    interface IIoWindow with
        member _.Read(off, _w) = int64 (match regs.TryGetValue off with true, v -> v | _ -> 0)
        member _.Write(off, _w, v) = regs.[off] <- int v; writes <- writes + 1; lastOff <- off; lastVal <- int v

let mapIoWindow (size: int64) (w: IIoWindow) : MmioBase =
    let p = HostMem.addWindow size w
    mmioOf (HostMem.mmioMap p size)

let mutable lastHwBitstreamDma = dmaOfDevice 0L
let mutable lastHwOutputDma = dmaOfDevice 0L
let mutable lastHwBatchOpcode = 0
let mutable hwDestroyedSessions = 0

let struct (_, batchKva, _, batchGtt) = allocZeroed 8192
let struct (_, rowStoreKva, _, rowStoreGtt) = allocZeroed (512 * 1024)
let struct (_, fenceKva, _, fenceGtt) = allocZeroed 4096
let struct (_, vcsRingKva, _, _) = allocZeroed 4096

let intelMmioWin = CaptureMmioWindow()
let intelMmioBase = mapIoWindow 0x200000L intelMmioWin
let intelPlat = (vdboxPlatformForDevice INTEL_DID_ARL_VST).Value
let intelRing = vcs0RingCreate intelPlat intelMmioBase vcsRingKva 4096<bytes>

let makeIntelVdboxBackend () : HardwareCodecAdapter =
    { BackendKind = intelPlat.BackendKind
      Supports = fun c m -> vdboxSupportsCodec intelPlat c m
      SubmitDecode = fun codec pic pixFmt bsBuf bsOff bsLen outBuf yStride uvRow refs ->
          lastHwBitstreamDma <- dmaAdd bsBuf.Dma (bytesI64 bsOff)
          lastHwOutputDma <- outBuf.Dma
          let job : VdboxDecodeJob =
              { Codec = codec; Picture = pic; PixelFormat = pixFmt
                BitstreamVa = gttVaAdd bsBuf.GpuVa (bytesI64 bsOff)
                BitstreamCapacity = bsLen
                OutputSurfaceVa = outBuf.GpuVa
                OutputYStride = yStride
                OutputUvRow = uvRow
                RowStoreVa = rowStoreGtt
                DpbRefVas = refs
                FenceVa = fenceGtt
                FenceSeqno = intelRing.NextFenceSeqno }
          match buildDecodeBatch intelPlat batchKva 8192<bytes> job with
          | CodecErr e -> CodecErr e
          | CodecOk r ->
              lastHwBatchOpcode <- r.PipelineOpcode
              let seq = vcs0SubmitBatch intelRing batchGtt fenceGtt
              // Hardware DMA writes decoded NV12/P010 directly into outBuf.Kva (0 CPU pixel copies!)
              kWr8 outBuf.Kva 0<bytes> 0x7A
              kWr8 outBuf.Kva ((yStride * uvRow) * 1<bytes>) 0x84
              CodecOk seq
      SubmitEncode = fun codec frame inBuf outBuf ->
          lastHwBitstreamDma <- outBuf.Dma
          lastHwOutputDma <- inBuf.Dma
          let job : VdboxEncodeJob =
              { Codec = codec; Width = frame.Width; Height = frame.Height
                YStride = frame.YStride; UvRow = frame.UvOffset / max 1 frame.YStride
                Qp = 24; IsIdr = (frame.Flags &&& SUBMIT_FLAG_KEYFRAME) <> 0
                InputSurfaceVa = inBuf.GpuVa; ReconSurfaceVa = rowStoreGtt; RefSurfaceVa = rowStoreGtt
                OutputBitstreamVa = outBuf.GpuVa; OutputCapacity = outBuf.CapacityBytes
                FenceVa = fenceGtt; FenceSeqno = intelRing.NextFenceSeqno }
          match buildAvcEncodeBatchZeroCopy intelPlat batchKva 8192<bytes> job with
          | CodecErr e -> CodecErr e
          | CodecOk r ->
              lastHwBatchOpcode <- r.PipelineOpcode
              vcs0SubmitBatch intelRing batchGtt fenceGtt |> ignore
              let nalHdr = if codec = Hevc then 0x26uy else 0x65uy
              writeOffHeapBytes outBuf.Kva 0 [| 0uy; 0uy; 0uy; 1uy; nalHdr; 0x88uy; 0x84uy; 0x21uy |]
              CodecOk (struct (8<bytes>, true))
      DestroySession = fun _ _ -> hwDestroyedSessions <- hwDestroyedSessions + 1 }

let vcnMmioWin = CaptureMmioWindow()
let vcnDbWin = CaptureMmioWindow()
let vcnMmio = mapIoWindow 0x40000L vcnMmioWin
let vcnDb = mapIoWindow 0x10000L vcnDbWin
let struct (_, vcnDecRingKva, _, _) = allocZeroed 4096
let struct (_, vcnEncRingKva, _, _) = allocZeroed 4096
let struct (_, vcnIbKva, vcnIbDma, _) = allocZeroed 4096
let struct (_, vcnMsgKva, vcnMsgDma, _) = allocZeroed 4096
let struct (_, vcnFbKva, vcnFbDma, _) = allocZeroed 4096
let struct (_, vcnFenceKva, vcnFenceDma, _) = allocZeroed 4096
let vcn30 = (vcnProfileForDevice AMD_DID_NAVI22).Value
let vcn30Ring = vcnRingCreate vcn30 vcnMmio vcnDb vcnDecRingKva 256 vcnEncRingKva 256

let makeAmdVcnBackend () : HardwareCodecAdapter =
    { BackendKind = vcn30.BackendKind
      Supports = fun c m -> vcnSupportsCodec vcn30 c m
      SubmitDecode = fun codec pic pixFmt bsBuf bsOff bsLen outBuf yStride uvRow _refs ->
          lastHwBitstreamDma <- dmaAdd bsBuf.Dma (bytesI64 bsOff)
          lastHwOutputDma <- outBuf.Dma
          let job : VcnDecodeJob =
              { SessionHandle = outBuf.OwnerSessionId; Codec = codec; Picture = pic; PixelFormat = pixFmt
                MsgKva = vcnMsgKva; MsgDma = vcnMsgDma
                BitstreamDma = dmaAdd bsBuf.Dma (bytesI64 bsOff); BitstreamLen = bsLen
                DpbDma = outBuf.Dma; DpbSizeBytes = outBuf.CapacityBytes
                TargetDma = outBuf.Dma; TargetYStride = yStride; TargetUvOffset = yStride * uvRow; TargetSizeBytes = outBuf.CapacityBytes
                FeedbackDma = vcnFbDma; FenceDma = vcnFenceDma }
          vcnWriteDecodeMsg job |> ignore
          let ibDw = vcnBuildDecodeIb vcnIbKva vcnMsgDma job.BitstreamDma bsLen outBuf.Dma outBuf.Dma vcnFbDma true
          let seq = vcnSubmitDecodeIb vcn30Ring vcnIbDma ibDw vcnFenceDma
          kWr8 outBuf.Kva 0<bytes> 0x6B
          kWr8 outBuf.Kva ((yStride * uvRow) * 1<bytes>) 0x92
          CodecOk (int64 seq)
      SubmitEncode = fun codec frame inBuf outBuf ->
          lastHwBitstreamDma <- outBuf.Dma
          lastHwOutputDma <- inBuf.Dma
          let job : VcnEncodeJob =
              { SessionHandle = inBuf.OwnerSessionId; Codec = codec; Width = frame.Width; Height = frame.Height
                YStride = frame.YStride; UvOffset = frame.UvOffset; Qp = 24; BitrateBps = 6000000
                FpsNum = 60; FpsDen = 1; IsKeyframe = (frame.Flags &&& SUBMIT_FLAG_KEYFRAME) <> 0; TaskId = 1
                InputDma = inBuf.Dma; OutputBitstreamDma = outBuf.Dma; OutputMaxBytes = outBuf.CapacityBytes
                FeedbackDma = vcnFbDma; ContextDma = vcnMsgDma; FenceDma = vcnFenceDma }
          let ibDw = vcnBuildEncodeIb vcnIbKva RENCODE_IB_PARAM_OP_ENCODE job
          vcnSubmitEncodeIb vcn30Ring vcnIbDma ibDw vcnFenceDma |> ignore
          let nalHdr = if codec = Hevc then 0x26uy else 0x65uy
          writeOffHeapBytes outBuf.Kva 0 [| 0uy; 0uy; 0uy; 1uy; nalHdr; 0x01uy; 0xAAuy; 0xBBuy |]
          CodecOk (struct (8<bytes>, true))
      DestroySession = fun _ _ -> hwDestroyedSessions <- hwDestroyedSessions + 1 }

// ---- Wire VideoCodecSvc.VideoCodecBroker -> NtMfPlat.MfVideoCodecPort ------

let mapCodecErr (e: CodecError) : int =
    match e with
    | DeniedAmbient -> VC_ERR_DENIED
    | SessionRevoked -> VC_ERR_REVOKED
    | PoolExhausted -> VC_ERR_POOL_EXHAUSTED
    | HardwareUnsupported -> VC_ERR_UNSUPPORTED
    | ResolutionExceeded | SurfaceQuotaExceeded | BitstreamQuotaExceeded | CodecNotAllowed | ModeNotAllowed -> VC_ERR_QUOTA
    | _ -> VC_ERR_INVALID

type WiredPortControl =
    { mutable Port: MfVideoCodecPort
      mutable RevokedFlag: bool
      mutable LastSessionId: int
      mutable NextBufHandleId: int
      mutable EncodeOutBufHandle: int
      mutable EncodeOutDma: DmaAddr }

let wireVideoCodecBrokerPort
    (backendName: string)
    (broker: VideoCodecBroker)
    (auth: VideoCodecAuthority)
    (grant: VideoCodecGrant)
    (backendSupports: VideoCodecId -> VideoCodecMode -> bool)
    : WiredPortControl =
    let ctrl =
        { Port = Unchecked.defaultof<MfVideoCodecPort>
          RevokedFlag = false
          LastSessionId = 0
          NextBufHandleId = 8000
          EncodeOutBufHandle = 0
          EncodeOutDma = dmaOfDevice 0L }
    let sessionPipes = System.Collections.Generic.Dictionary<int, KPtr>()
    let sessionLeases = System.Collections.Generic.Dictionary<int64, DecodedFrameLease>()
    let sessionSurfBytes = System.Collections.Generic.Dictionary<int, int>()
    let port : MfVideoCodecPort =
        { BackendName = backendName
          AllowedCodecsMask = grant.AllowedCodecsMask
          AllowedModesMask = grant.AllowedModesMask
          MaxWidth = grant.MaxWidth
          MaxHeight = grant.MaxHeight
          MaxDpbSurfaces = grant.MaxDpbSurfaces
          MaxBitstreamBytes = grant.MaxBitstreamBytes
          AllowGpuScanoutImport = grant.AllowGpuScanoutImport
          IsRevoked = fun () -> ctrl.RevokedFlag
          SupportsCodecMode = fun cWire mWire ->
              match codecFromWire cWire, modeFromWire mWire with
              | Some c, Some m -> backendSupports c m
              | _ -> false
          OpenSession = fun cWire mWire pfWire w h fpsN fpsD brKbps dpb ->
              if ctrl.RevokedFlag then Error VC_ERR_REVOKED
              else
                  match codecFromWire cWire, modeFromWire mWire, pixelFormatFromWire pfWire with
                  | Some c, Some m, Some pf ->
                      let pipeKva, pipeCap =
                          if m = Decode then
                              let struct (_, pk, _, _) = allocZeroed (int (vcodecPipeBytes 16))
                              pk, 16
                          else kptrNull, 0
                      match openSession broker grant c m pf w h fpsN fpsD brKbps dpb pipeKva pipeCap with
                      | CodecErr e -> Error (mapCodecErr e)
                      | CodecOk sid ->
                          ctrl.LastSessionId <- sid
                          sessionPipes.[sid] <- pipeKva
                          let struct (_, _, _, surfBytes) = surfaceLayout pf w h
                          sessionSurfBytes.[sid] <- surfBytes
                          if m = Decode then
                              // Pre-allocate bounded off-heap NV12/P010 DPB surfaces in VideoCodec/1 (0 copies!)
                              for _ = 0 to dpb - 1 do
                                  let struct (spa, skva, sdma, sgtt) = allocZeroed surfBytes
                                  let hid = ctrl.NextBufHandleId
                                  ctrl.NextBufHandleId <- hid + 1
                                  match registerOffHeapBuffer broker sid (bufH hid) skva spa sdma sgtt (surfBytes * 1<bytes>) with
                                  | CodecOk sRef -> attachDpbSurface broker sid sRef |> ignore
                                  | CodecErr _ -> ()
                          else
                              // Pre-allocate off-heap output bitstream buffer for zero-copy encode
                              let struct (opa, okva, odma, ogtt) = allocZeroed 65536
                              let ohid = ctrl.NextBufHandleId
                              ctrl.NextBufHandleId <- ohid + 1
                              match registerOffHeapBuffer broker sid (bufH ohid) okva opa odma ogtt 65536<bytes> with
                              | CodecOk _ ->
                                  ctrl.EncodeOutBufHandle <- ohid
                                  ctrl.EncodeOutDma <- odma
                              | CodecErr _ -> ()
                          Ok sid
                  | _ -> Error VC_ERR_INVALID
          AttachSessionBuffer = fun sid reqHandle va cap ->
              if ctrl.RevokedFlag then Error VC_ERR_REVOKED
              else
                  let hid = if reqHandle > 0 then reqHandle else (let h = ctrl.NextBufHandleId in ctrl.NextBufHandleId <- h + 1; h)
                  let raw = mfVaRaw va
                  let kva = kptrOf raw
                  let pa = paddrOf raw
                  let dma = dmaOfPaddr pa
                  let gtt = gttVaFromDma dma
                  match registerOffHeapBuffer broker sid (bufH hid) kva pa dma gtt (cap * 1<bytes>) with
                  | CodecOk _ -> Ok hid
                  | CodecErr e -> Error (mapCodecErr e)
          SubmitDecodeZeroCopy = fun sid hdl off len ptsNs flags ->
              if ctrl.RevokedFlag then Error VC_ERR_REVOKED
              else
                  let desc : BitstreamSliceDesc =
                      { SessionId = sid
                        BufHandle = bufH hdl
                        Offset = off * 1<bytes>
                        Length = len * 1<bytes>
                        PtsNs = ptsNs * 1L<ns>
                        Flags = flags }
                  match enqueueBitstreamDescriptor broker desc with
                  | CodecErr e -> Error (mapCodecErr e)
                  | CodecOk () ->
                      match processNextDecodeFromPipe broker sid with
                      | CodecErr e -> Error (mapCodecErr e)
                      | CodecOk lease ->
                          sessionLeases.[lease.LeaseId] <- lease
                          let sBytes = match sessionSurfBytes.TryGetValue sid with true, v -> v | _ -> lease.YStride * lease.Height * 2
                          Ok
                              { LeaseId = lease.LeaseId
                                Generation = lease.Generation
                                SessionId = lease.SessionId
                                SurfaceSlot = lease.SurfaceSlot
                                BufHandle = bufRaw lease.BufHandle
                                Width = lease.Width
                                Height = lease.Height
                                YStride = lease.YStride
                                UvOffset = lease.UvOffset
                                UvStride = lease.UvStride
                                PixelFmtWire = pixelFormatToWire lease.PixelFormat
                                PtsNs = int64 lease.PtsNs
                                GpuSurfaceToken = lease.GpuSurfaceToken
                                FrameVa = mfVaOf (kptrRaw lease.FrameKva)
                                FrameDma = mfDmaOf (dmaRaw lease.FrameDma)
                                FrameGpuVa = mfGttVaOf (gttVaRaw lease.FrameGpuVa)
                                SurfaceBytes = sBytes }
          ImportGpuSurface = fun mfLease ->
              if ctrl.RevokedFlag then Error VC_ERR_REVOKED
              else
                  match sessionLeases.TryGetValue mfLease.LeaseId with
                  | false, _ -> Error VC_ERR_INVALID
                  | true, vcLease ->
                      match importGpuSurface broker vcLease with
                      | CodecErr e -> Error (mapCodecErr e)
                      | CodecOk imp ->
                          Ok
                              { GpuSurfaceToken = imp.GpuSurfaceToken
                                Fourcc = imp.Fourcc
                                Width = imp.Width
                                Height = imp.Height
                                YStride = imp.YStride
                                UvOffset = imp.UvOffset
                                UvStride = imp.UvStride
                                SurfaceDma = mfDmaOf (dmaRaw imp.SurfaceDma)
                                SurfaceGpuVa = mfGttVaOf (gttVaRaw imp.SurfaceGpuVa)
                                ReadOnly = imp.ReadOnly }
          SubmitEncodeZeroCopy = fun sid inHdl outHdl w h yStride uvOff uvStride pfWire ptsNs flags ->
              if ctrl.RevokedFlag then Error VC_ERR_REVOKED
              else
                  let actualOut = if outHdl > 0 then outHdl else ctrl.EncodeOutBufHandle
                  let pf = match pixelFormatFromWire pfWire with Some f -> f | None -> Nv12
                  let fd : EncodeFrameDesc =
                      { SessionId = sid; BufHandle = bufH inHdl; Width = w; Height = h
                        YStride = yStride; UvOffset = uvOff; UvStride = uvStride
                        PixelFormat = pf; PtsNs = ptsNs * 1L<ns>; Flags = flags }
                  match encodeFrameDirect broker fd (bufH actualOut) with
                  | CodecErr e -> Error (mapCodecErr e)
                  | CodecOk pkt ->
                      Ok
                          { LeaseId = pkt.LeaseId
                            Generation = pkt.Generation
                            SessionId = pkt.SessionId
                            Seq = pkt.Seq
                            BufHandle = bufRaw pkt.BufHandle
                            Offset = int pkt.Offset
                            Length = int pkt.Length
                            PtsNs = int64 pkt.PtsNs
                            IsKeyframe = pkt.IsKeyframe
                            PacketVa = mfVaOf (kptrRaw pkt.PacketKva)
                            PacketDma = mfDmaOf (dmaRaw pkt.PacketDma) }
          ReleaseDecodedLease = fun sid lid gen ->
              match releaseDecodedLease broker sid lid gen with
              | CodecOk () -> Ok ()
              | CodecErr e -> Error (mapCodecErr e)
          CloseSession = fun sid ->
              revokeSession broker auth sid |> ignore }
    ctrl.Port <- port
    ctrl

// ============================================================================
// TEST 1: Core Media Foundation Lifecycle, Objects & Fail-Closed No-Cap Check
// ============================================================================
resetEnvironment ()

let gCatDec = writeGuidBuf MFT_CATEGORY_VIDEO_DECODER
let gCatEnc = writeGuidBuf MFT_CATEGORY_VIDEO_ENCODER
let gMajorVideo = writeGuidBuf MF_MT_MAJOR_TYPE
let gSubtype = writeGuidBuf MF_MT_SUBTYPE
let gFrameSize = writeGuidBuf MF_MT_FRAME_SIZE
let gFrameRate = writeGuidBuf MF_MT_FRAME_RATE
let gAvgBitrate = writeGuidBuf MF_MT_AVG_BITRATE
let gD3d11Aware = writeGuidBuf MF_SA_D3D11_AWARE
let gDynFmt = writeGuidBuf MFT_SUPPORT_DYNAMIC_FORMAT_CHANGE
let gCleanPoint = writeGuidBuf MFSampleExtension_CleanPoint
let gIidTransform = writeGuidBuf IID_IMFTransform
let gIidDxgiBuf = writeGuidBuf IID_IMFDXGIBuffer
let gIid2DBuf = writeGuidBuf IID_IMF2DBuffer
let gIidTex2D = writeGuidBuf IID_ID3D11Texture2D
let gIidDev = writeGuidBuf IID_ID3D11Device
let gVidMajorVal = writeGuidBuf MFMediaType_Video
let gH264Val = writeGuidBuf MFVideoFormat_H264
let gHevcVal = writeGuidBuf MFVideoFormat_HEVC
let gVp9Val = writeGuidBuf MFVideoFormat_VP90
let gAv1Val = writeGuidBuf MFVideoFormat_AV01
let gNv12Val = writeGuidBuf MFVideoFormat_NV12
let gP010Val = writeGuidBuf MFVideoFormat_P010

let pOutPtr = allocNativeBuf 8
let pOutU32 = allocNativeBuf 4
let pOutU64 = allocNativeBuf 8
let pOutPtr2 = allocNativeBuf 8

// Before MFStartup, MFTEnumEx must return MF_E_PLATFORM_NOT_INITIALIZED
check "MFTEnumEx before MFStartup returns MF_E_PLATFORM_NOT_INITIALIZED"
    (MFTEnumEx gCatDec MFT_ENUM_FLAG_HARDWARE 0L 0L pOutPtr pOutU32 = MF_E_PLATFORM_NOT_INITIALIZED)

check "MFStartup succeeds" (MFStartup MF_VERSION MFSTARTUP_FULL = MF_S_OK)

// Core objects: Attributes, MediaType, Sample, MemoryBuffer, 2DMediaBuffer, DXGIDeviceManager
check "MFCreateAttributes succeeds" (MFCreateAttributes pOutPtr 4u = MF_S_OK && read64 pOutPtr <> 0L)
let attrObj = read64 pOutPtr
check "IMFAttributes SetUINT32/GetUINT32 roundtrip"
    (mfAttrSetU32 attrObj gD3d11Aware 1u = MF_S_OK && mfAttrGetU32 attrObj gD3d11Aware pOutU32 = MF_S_OK && read32 pOutU32 = 1)
check "IMFAttributes SetUINT64/GetUINT64 roundtrip"
    (mfAttrSetU64 attrObj gFrameSize (packSize64 1920 1080) = MF_S_OK && mfAttrGetU64 attrObj gFrameSize pOutU64 = MF_S_OK && uint64 (read64 pOutU64) = packSize64 1920 1080)
check "IMFAttributes Release returns 0" (mfComRelease attrObj = 0u)

check "MFCreate2DMediaBuffer NV12 1920x1080 + QI(IMF2DBuffer) Lock2D" (
    MFCreate2DMediaBuffer 1920u 1080u (uint32 FOURCC_NV12) 0 pOutPtr = MF_S_OK && (
        let b2d = read64 pOutPtr
        let hrQi = mfComQueryInterface b2d gIid2DBuf pOutPtr2
        let b2dView = read64 pOutPtr2
        let pScan = allocNativeBuf 8
        let pPitch = allocNativeBuf 4
        let hrLock = mf2DLock b2dView pScan pPitch
        let ok = hrQi = MF_S_OK && hrLock = MF_S_OK && read64 pScan <> 0L && read32 pPitch >= 1920
        mf2DUnlock b2dView |> ignore
        mfComRelease b2dView |> ignore
        mfComRelease b2d |> ignore
        ok))

// Create a real pure-F# D3D11 Device + Texture2D and wire through MFCreateDXGIDeviceManager & MFCreateDXGISurfaceBuffer!
let pD3dDev = allocNativeBuf 8
let pD3dCtx = allocNativeBuf 8
let pFeatLvl = allocNativeBuf 4
check "D3D11CreateDevice succeeds for MF DXGI interop"
    (D3D11CreateDevice 0L 1 0L 0u 0L 0u 7u pD3dDev pFeatLvl pD3dCtx = S_OK && read64 pD3dDev <> 0L)
let d3dDev = read64 pD3dDev
let d3dCtx = read64 pD3dCtx

let pResetTok = allocNativeBuf 4
let pDevMgr = allocNativeBuf 8
check "MFCreateDXGIDeviceManager succeeds" (MFCreateDXGIDeviceManager pResetTok pDevMgr = MF_S_OK && read64 pDevMgr <> 0L)
let resetTok = uint32 (read32 pResetTok)
let devMgr = read64 pDevMgr
check "IMFDXGIDeviceManager::ResetDevice rejects wrong token" (mfDevMgrReset devMgr d3dDev (resetTok + 99u) = MF_E_INVALIDARG)
check "IMFDXGIDeviceManager::ResetDevice binds real ID3D11Device" (mfDevMgrReset devMgr d3dDev resetTok = MF_S_OK)
let pDevHandle = allocNativeBuf 8
check "IMFDXGIDeviceManager::OpenDeviceHandle + LockDevice + UnlockDevice" (
    mfDevMgrOpen devMgr pDevHandle = MF_S_OK && (
        let hDev = read64 pDevHandle
        let pLockedDev = allocNativeBuf 8
        let ok =
            mfDevMgrLock devMgr hDev gIidDev pLockedDev 1 = MF_S_OK
            && read64 pLockedDev = d3dDev
            && mfDevMgrUnlock devMgr hDev 0 = MF_S_OK
            && mfDevMgrClose devMgr hDev = MF_S_OK
        if read64 pLockedDev <> 0L then releaseD3dComPtr (read64 pLockedDev) |> ignore
        ok))

// MFCreateDXGISurfaceBuffer wrapping a real D3D11 Texture2D
let texDesc = allocNativeBuf 44
write32 (texDesc + 0L) 1280  // Width
write32 (texDesc + 4L) 720   // Height
write32 (texDesc + 8L) 1     // MipLevels
write32 (texDesc + 12L) 1    // ArraySize
write32 (texDesc + 16L) DXGI_FORMAT_B8G8R8A8_UNORM
write32 (texDesc + 20L) 1    // SampleCount
let pTex2D = allocNativeBuf 8
check "MFCreateDXGISurfaceBuffer wraps real D3D11 Texture2D zero-copy" (
    fsiCreateTexture2D d3dDev texDesc 0L pTex2D = S_OK && (
        let tex = read64 pTex2D
        let hrBuf = MFCreateDXGISurfaceBuffer gIidTex2D tex 0u 0 pOutPtr
        let mbuf = read64 pOutPtr
        let hrQi = mfComQueryInterface mbuf gIidDxgiBuf pOutPtr2
        let dbuf = read64 pOutPtr2
        let pResOut = allocNativeBuf 8
        let hrRes = mfDxgiBufGetRes dbuf gIidTex2D pResOut
        let ok = hrBuf = MF_S_OK && hrQi = MF_S_OK && hrRes = MF_S_OK && read64 pResOut = tex
        if read64 pResOut <> 0L then releaseD3dComPtr (read64 pResOut) |> ignore
        mfComRelease dbuf |> ignore
        mfComRelease mbuf |> ignore
        releaseD3dComPtr tex |> ignore
        ok))

// mf.dll and mfreadwrite.dll factories work cleanly
check "mf.dll & mfreadwrite.dll factories create valid COM objects" (
    let ok1 = MFCreateMediaSession 0L pOutPtr = MF_S_OK && read64 pOutPtr <> 0L
    if read64 pOutPtr <> 0L then mfComRelease (read64 pOutPtr) |> ignore
    let ok2 = MFCreateTopology pOutPtr = MF_S_OK && read64 pOutPtr <> 0L
    if read64 pOutPtr <> 0L then mfComRelease (read64 pOutPtr) |> ignore
    let ok3 = MFCreateSourceReaderFromURL 0L 0L pOutPtr = MF_S_OK && read64 pOutPtr <> 0L
    if read64 pOutPtr <> 0L then mfComRelease (read64 pOutPtr) |> ignore
    let ok4 = MFCreateSinkWriterFromURL 0L 0L 0L pOutPtr = MF_S_OK && read64 pOutPtr <> 0L
    if read64 pOutPtr <> 0L then mfComRelease (read64 pOutPtr) |> ignore
    ok1 && ok2 && ok3 && ok4)

// FAIL-CLOSED CAPABILITY CHECK: NT Environment with NO VideoCodec/1 cap -> 0 hardware MFTs!
unbindVideoCodecPort ()
check "NO VideoCodec/1 cap -> MFTEnumEx(DECODER) returns 0 hardware MFTs cleanly"
    (MFTEnumEx gCatDec MFT_ENUM_FLAG_HARDWARE 0L 0L pOutPtr pOutU32 = MF_S_OK && read32 pOutU32 = 0 && read64 pOutPtr = 0L)
check "NO VideoCodec/1 cap -> MFTEnumEx(ENCODER) returns 0 hardware MFTs cleanly"
    (MFTEnumEx gCatEnc MFT_ENUM_FLAG_HARDWARE 0L 0L pOutPtr pOutU32 = MF_S_OK && read32 pOutU32 = 0 && read64 pOutPtr = 0L)

// ---- Shared End-to-End Decode & Encode Pipeline Runner ---------------------

let h264Au = buildH264IdrAccessUnit 1920 1080
let hevcAu = buildHevcIdrAccessUnit 3840 2160 10
let vp9Au = buildVp9Keyframe 1280 720 2
let av1Au = buildAv1Keyframe 2560 1440

let runDecodePipeline
    (hwLabel: string)
    (broker: VideoCodecBroker)
    (codecLabel: string)
    (inSubtype: int64 * int64)
    (outSubtype: int64 * int64)
    (expectedFourcc: int)
    (expectedPixelByte: int)
    (expectedOpcodeOpt: int option)
    (w: int) (h: int)
    (auBytes: byte[]) =
    let inInfo = writeMftTypeInfo MFMediaType_Video inSubtype
    let outInfo = writeMftTypeInfo MFMediaType_Video outSubtype
    let pActArr = allocNativeBuf 8
    let pActCnt = allocNativeBuf 4
    let hrEnum = MFTEnumEx gCatDec MFT_ENUM_FLAG_HARDWARE inInfo outInfo pActArr pActCnt
    check $"{hwLabel} {codecLabel}: MFTEnumEx returns 1 hardware MFT" (hrEnum = MF_S_OK && read32 pActCnt = 1 && read64 pActArr <> 0L)
    let actObj = read64 (read64 pActArr)

    let pMft = allocNativeBuf 8
    check $"{hwLabel} {codecLabel}: IMFActivate::ActivateObject(IMFTransform)"
        (mfActivateObj actObj gIidTransform pMft = MF_S_OK && read64 pMft <> 0L)
    let mft = read64 pMft

    // Verify stream limits, count, IDs, stream info, and MFT attributes (D3D11_AWARE + DYNAMIC_FORMAT_CHANGE)
    let pA = allocNativeBuf 4
    let pB = allocNativeBuf 4
    let pC = allocNativeBuf 4
    let pD = allocNativeBuf 4
    check $"{hwLabel} {codecLabel}: GetStreamLimits/Count/IDs = 1 in, 1 out" (
        mfMftGetStreamLimits mft pA pB pC pD = MF_S_OK && read32 pA = 1 && read32 pD = 1
        && mfMftGetStreamCount mft pA pB = MF_S_OK && read32 pA = 1 && read32 pB = 1
        && mfMftGetStreamIDs mft 1u pA 1u pB = MF_S_OK && read32 pA = 0 && read32 pB = 0)

    let pInInfo = allocNativeBuf 24
    let pOutInfo = allocNativeBuf 12
    check $"{hwLabel} {codecLabel}: GetOutputStreamInfo advertises PROVIDES_SAMPLES" (
        mfMftGetInStreamInfo mft 0u pInInfo = MF_S_OK
        && mfMftGetOutStreamInfo mft 0u pOutInfo = MF_S_OK
        && (read32 pOutInfo &&& MFT_OUTPUT_STREAM_PROVIDES_SAMPLES) <> 0)

    let pMftAttrs = allocNativeBuf 8
    check $"{hwLabel} {codecLabel}: GetAttributes advertises MF_SA_D3D11_AWARE=1 & MFT_SUPPORT_DYNAMIC_FORMAT_CHANGE=1" (
        mfMftGetAttrs mft pMftAttrs = MF_S_OK && (
            let ma = read64 pMftAttrs
            let ok1 = mfAttrGetU32 ma gD3d11Aware pOutU32 = MF_S_OK && read32 pOutU32 = 1
            let ok2 = mfAttrGetU32 ma gDynFmt pOutU32 = MF_S_OK && read32 pOutU32 = 1
            mfComRelease ma |> ignore
            ok1 && ok2))

    // Bind D3D11 DXGI Device Manager
    check $"{hwLabel} {codecLabel}: ProcessMessage(SET_D3D_MANAGER)"
        (mfMftProcessMsg mft MFT_MESSAGE_SET_D3D_MANAGER devMgr = MF_S_OK)

    // Negotiate Input & Output MediaTypes (NV12 / P010)
    let pAvailIn = allocNativeBuf 8
    let pAvailOut = allocNativeBuf 8
    check $"{hwLabel} {codecLabel}: GetInputAvailableType & GetOutputAvailableType" (
        mfMftGetInAvailType mft 0u 0u pAvailIn = MF_S_OK && read64 pAvailIn <> 0L
        && mfMftGetOutAvailType mft 0u 0u pAvailOut = MF_S_OK && read64 pAvailOut <> 0L)
    mfComRelease (read64 pAvailIn) |> ignore
    mfComRelease (read64 pAvailOut) |> ignore

    let pInMt = allocNativeBuf 8
    MFCreateMediaType pInMt |> ignore
    let inMt = read64 pInMt
    mfAttrSetGuid inMt gMajorVideo gVidMajorVal |> ignore
    mfAttrSetGuid inMt gSubtype (writeGuidBuf inSubtype) |> ignore
    mfAttrSetU64 inMt gFrameSize (packSize64 w h) |> ignore
    mfAttrSetU64 inMt gFrameRate (packSize64 60 1) |> ignore

    let pOutMt = allocNativeBuf 8
    MFCreateMediaType pOutMt |> ignore
    let outMt = read64 pOutMt
    mfAttrSetGuid outMt gMajorVideo gVidMajorVal |> ignore
    mfAttrSetGuid outMt gSubtype (writeGuidBuf outSubtype) |> ignore
    mfAttrSetU64 outMt gFrameSize (packSize64 w h) |> ignore

    check $"{hwLabel} {codecLabel}: SetInputType & SetOutputType"
        (mfMftSetInType mft 0u inMt 0u = MF_S_OK && mfMftSetOutType mft 0u outMt 0u = MF_S_OK)
    check $"{hwLabel} {codecLabel}: ProcessMessage(BEGIN_STREAMING & START_OF_STREAM)"
        (mfMftProcessMsg mft MFT_MESSAGE_NOTIFY_BEGIN_STREAMING 0L = MF_S_OK
         && mfMftProcessMsg mft MFT_MESSAGE_NOTIFY_START_OF_STREAM 0L = MF_S_OK)

    let sid = mfTransformGetSessionId mft
    check $"{hwLabel} {codecLabel}: VideoCodec/1 session opened (sid={sid})" (sid > 0)

    // Register off-heap bitstream buffer in VideoCodec/1 at non-zero offset (64 bytes) for 0-copy DMA proof!
    let struct (bsPa, bsKva, bsDma, bsGtt) = allocZeroed 65536
    writeOffHeapBytes bsKva 64 auBytes
    let bsHandle = 9000 + sid * 10 + 1
    let _ = registerOffHeapBuffer broker sid (bufH bsHandle) bsKva bsPa bsDma bsGtt 65536<bytes>
    let inBufObj = mfCreateOffHeapBitstreamBuffer bsHandle (mfVaOf (kptrRaw bsKva)) 64 auBytes.Length 65536

    let pInSample = allocNativeBuf 8
    MFCreateSample pInSample |> ignore
    let inSample = read64 pInSample
    mfSampleSetTime inSample 166667L |> ignore // 16.6667 ms in 100ns units
    mfSampleAddBuf inSample inBufObj |> ignore
    mfAttrSetU32 inSample gCleanPoint 1u |> ignore

    // ProcessInput -> 0-copy into VideoCodec/1 -> Intel VDBOX / AMD VCN!
    check $"{hwLabel} {codecLabel}: ProcessInput zero-copy succeeds"
        (mfMftProcessIn mft 0u inSample 0u = MF_S_OK)
    check $"{hwLabel} {codecLabel}: exact off-heap bitstream DMA address (offset +64, bsCopies=0)"
        (lastHwBitstreamDma = dmaAdd bsDma 64L<bytes>)
    match expectedOpcodeOpt with
    | Some op -> check $"{hwLabel} {codecLabel}: expected VDBOX pipeline opcode" (lastHwBatchOpcode = op)
    | None -> ()

    // ProcessOutput -> IMFSample + IMFDXGIBuffer carrying zero-copy GpuSurfaceImportDesc!
    let outDataBuf = allocNativeBuf 32
    let pOutStatus = allocNativeBuf 4
    check $"{hwLabel} {codecLabel}: ProcessOutput returns zero-copy IMFSample"
        (mfMftProcessOut mft 0u 1u outDataBuf pOutStatus = MF_S_OK && read64 (outDataBuf + 8L) <> 0L)
    let outSample = read64 (outDataBuf + 8L)

    let pOutBuf = allocNativeBuf 8
    check $"{hwLabel} {codecLabel}: IMFSample::GetBufferByIndex(0) returns buffer"
        (mfSampleGetBufByIdx outSample 0u pOutBuf = MF_S_OK && read64 pOutBuf <> 0L)
    let outBuf = read64 pOutBuf

    let pDxgiBuf = allocNativeBuf 8
    check $"{hwLabel} {codecLabel}: QI(IID_IMFDXGIBuffer) succeeds"
        (mfComQueryInterface outBuf gIidDxgiBuf pDxgiBuf = MF_S_OK && read64 pDxgiBuf <> 0L)
    let dxgiBuf = read64 pDxgiBuf

    // Verify zero-copy GpuSurfaceImportDesc
    match mfDxgiBufTryGetGpuImport dxgiBuf, mfDxgiBufTryGetDecodedFrame dxgiBuf with
    | Some imp, Some df ->
        check $"{hwLabel} {codecLabel}: IMFDXGIBuffer carries exact zero-copy GpuSurfaceImportDesc"
            (imp.Fourcc = expectedFourcc && imp.Width = w && imp.Height = h && imp.ReadOnly
             && mfDmaRaw imp.SurfaceDma = dmaRaw lastHwOutputDma
             && kRd8 (kptrOf (mfVaRaw df.FrameVa)) 0<bytes> = expectedPixelByte)
        // Verify IMFDXGIBuffer::GetResource(IID_ID3D11Texture2D) hands exact off-heap FrameVa straight into d3d11.dll!
        let pD3dOutTex = allocNativeBuf 8
        let hrRes = mfDxgiBufGetRes dxgiBuf gIidTex2D pD3dOutTex
        let d3dOutTex = read64 pD3dOutTex
        let (texAddr, texW, texH, texPitch) = fsiGetTex2DBufAddr d3dOutTex
        check $"{hwLabel} {codecLabel}: IMFDXGIBuffer::GetResource -> d3d11.dll ID3D11Texture2D EXACT zero-copy VA (pxCopies=0)"
            (hrRes = MF_S_OK && d3dOutTex <> 0L && texAddr = mfVaRaw df.FrameVa && texW = w && texH = h && texPitch = df.YStride)
        // While sample + texture are held, active leased surface count is 1
        check $"{hwLabel} {codecLabel}: active DPB surface leased while sample/tex live"
            (activeLeasedSurfaces broker = 1)
        // Release D3D11 texture, IMFDXGIBuffer, outBuf, and IMFSample -> lease auto-releases to 0!
        releaseD3dComPtr d3dOutTex |> ignore
    | _ -> check $"{hwLabel} {codecLabel}: IMFDXGIBuffer has GpuSurfaceImportDesc" false

    mfComRelease dxgiBuf |> ignore
    mfComRelease outBuf |> ignore
    mfComRelease outSample |> ignore
    check $"{hwLabel} {codecLabel}: COM sample Release() auto-releases VideoCodec/1 lease (activeSurfaces=0)"
        (activeLeasedSurfaces broker = 0)

    // Clean up MFT + media types + input sample
    mfComRelease inSample |> ignore
    mfComRelease inBufObj |> ignore
    mfComRelease inMt |> ignore
    mfComRelease outMt |> ignore
    mfComRelease mft |> ignore
    mfComRelease actObj |> ignore

let runEncodePipeline
    (hwLabel: string)
    (broker: VideoCodecBroker)
    (ctrl: WiredPortControl)
    (codecLabel: string)
    (outSubtype: int64 * int64)
    (expectedNalHdr: int)
    (w: int) (h: int) =
    let inInfo = writeMftTypeInfo MFMediaType_Video MFVideoFormat_NV12
    let outInfo = writeMftTypeInfo MFMediaType_Video outSubtype
    let pActArr = allocNativeBuf 8
    let pActCnt = allocNativeBuf 4
    let hrEnum = MFTEnumEx gCatEnc MFT_ENUM_FLAG_HARDWARE inInfo outInfo pActArr pActCnt
    check $"{hwLabel} {codecLabel} ENC: MFTEnumEx returns 1 hardware encoder MFT"
        (hrEnum = MF_S_OK && read32 pActCnt = 1 && read64 pActArr <> 0L)
    let actObj = read64 (read64 pActArr)

    let pMft = allocNativeBuf 8
    check $"{hwLabel} {codecLabel} ENC: ActivateObject(IMFTransform)"
        (mfActivateObj actObj gIidTransform pMft = MF_S_OK && read64 pMft <> 0L)
    let mft = read64 pMft

    let pInMt = allocNativeBuf 8
    MFCreateMediaType pInMt |> ignore
    let inMt = read64 pInMt
    mfAttrSetGuid inMt gMajorVideo gVidMajorVal |> ignore
    mfAttrSetGuid inMt gSubtype gNv12Val |> ignore
    mfAttrSetU64 inMt gFrameSize (packSize64 w h) |> ignore
    mfAttrSetU64 inMt gFrameRate (packSize64 60 1) |> ignore

    let pOutMt = allocNativeBuf 8
    MFCreateMediaType pOutMt |> ignore
    let outMt = read64 pOutMt
    mfAttrSetGuid outMt gMajorVideo gVidMajorVal |> ignore
    mfAttrSetGuid outMt gSubtype (writeGuidBuf outSubtype) |> ignore
    mfAttrSetU64 outMt gFrameSize (packSize64 w h) |> ignore
    mfAttrSetU32 outMt gAvgBitrate 6000000u |> ignore

    check $"{hwLabel} {codecLabel} ENC: SetInputType(NV12) & SetOutputType({codecLabel})"
        (mfMftSetInType mft 0u inMt 0u = MF_S_OK && mfMftSetOutType mft 0u outMt 0u = MF_S_OK)
    check $"{hwLabel} {codecLabel} ENC: BEGIN_STREAMING opens VideoCodec/1 encode session"
        (mfMftProcessMsg mft MFT_MESSAGE_NOTIFY_BEGIN_STREAMING 0L = MF_S_OK && mfTransformGetSessionId mft > 0)

    let sid = mfTransformGetSessionId mft
    let struct (yStride, _, _, surfBytes) = surfaceLayout Nv12 w h
    let struct (fPa, fKva, fDma, fGtt) = allocZeroed surfBytes
    let fHandle = 9500 + sid * 10 + 1
    let _ = registerOffHeapBuffer broker sid (bufH fHandle) fKva fPa fDma fGtt (surfBytes * 1<bytes>)
    let inFrameBuf = mfCreateOffHeapFrameBuffer fHandle (mfVaOf (kptrRaw fKva)) w h yStride FOURCC_NV12 surfBytes

    let pInSample = allocNativeBuf 8
    MFCreateSample pInSample |> ignore
    let inSample = read64 pInSample
    mfSampleSetTime inSample 333333L |> ignore
    mfSampleAddBuf inSample inFrameBuf |> ignore
    mfAttrSetU32 inSample gCleanPoint 1u |> ignore

    check $"{hwLabel} {codecLabel} ENC: ProcessInput zero-copy NV12 frame succeeds"
        (mfMftProcessIn mft 0u inSample 0u = MF_S_OK)
    check $"{hwLabel} {codecLabel} ENC: exact off-heap NV12 & output bitstream DMA handoff"
        (lastHwOutputDma = fDma && lastHwBitstreamDma = ctrl.EncodeOutDma)

    let outDataBuf = allocNativeBuf 32
    let pOutStatus = allocNativeBuf 4
    check $"{hwLabel} {codecLabel} ENC: ProcessOutput returns zero-copy encoded packet IMFSample"
        (mfMftProcessOut mft 0u 1u outDataBuf pOutStatus = MF_S_OK && read64 (outDataBuf + 8L) <> 0L)
    let outSample = read64 (outDataBuf + 8L)
    let pOutBuf = allocNativeBuf 8
    mfSampleGetBufByIdx outSample 0u pOutBuf |> ignore
    let outBuf = read64 pOutBuf
    match mfBufTryGetEncodedPacket outBuf with
    | Some pkt ->
        check $"{hwLabel} {codecLabel} ENC: zero-copy Annex-B IDR output & CleanPoint=1"
            (pkt.IsKeyframe && pkt.Length = 8
             && mfDmaRaw pkt.PacketDma = dmaRaw ctrl.EncodeOutDma
             && kRd8 (kptrOf (mfVaRaw pkt.PacketVa)) 4<bytes> = expectedNalHdr
             && mfAttrGetU32 outSample gCleanPoint pOutU32 = MF_S_OK && read32 pOutU32 = 1)
    | None -> check $"{hwLabel} {codecLabel} ENC: encoded packet metadata present" false

    mfComRelease outBuf |> ignore
    mfComRelease outSample |> ignore
    mfComRelease inSample |> ignore
    mfComRelease inFrameBuf |> ignore
    mfComRelease inMt |> ignore
    mfComRelease outMt |> ignore
    mfComRelease mft |> ignore
    mfComRelease actObj |> ignore

// ============================================================================
// TEST 2: Intel VDBOX Gen12 Xe-LPG (0x7D67) — 4 Decode + 2 Encode Zero-Copy!
// ============================================================================
let struct (intelBroker, intelAuth) = createBroker 0xA1B2C3D4L (makeIntelVdboxBackend ())
let intelGrant =
    match mintCodecGrant intelBroker intelAuth 1001 CODEC_MASK_ALL MODE_MASK_BOTH 3840 2160 4 262144 true with
    | CodecOk g -> g | CodecErr e -> failwithf "intelGrant failed: %A" e
let intelCtrl = wireVideoCodecBrokerPort "Intel-VDBOX-0x7D67" intelBroker intelAuth intelGrant (vdboxSupportsCodec intelPlat)
bindVideoCodecPort intelCtrl.Port

// Enumerate all decoders & encoders without filter
check "Intel 0x7D67: MFTEnumEx(DECODER, unfiltered) returns 4 HW MFTs (H264/HEVC/VP9/AV1)" (
    MFTEnumEx gCatDec MFT_ENUM_FLAG_HARDWARE 0L 0L pOutPtr pOutU32 = MF_S_OK && read32 pOutU32 = 4 && (
        let arr = read64 pOutPtr
        for i = 0 to 3 do mfComRelease (read64 (arr + int64 i * 8L)) |> ignore
        true))
check "Intel 0x7D67: MFTEnumEx(ENCODER, unfiltered) returns 2 HW MFTs (H264/HEVC)" (
    MFTEnumEx gCatEnc MFT_ENUM_FLAG_HARDWARE 0L 0L pOutPtr pOutU32 = MF_S_OK && read32 pOutU32 = 2 && (
        let arr = read64 pOutPtr
        for i = 0 to 1 do mfComRelease (read64 (arr + int64 i * 8L)) |> ignore
        true))

runDecodePipeline "Intel-0x7D67" intelBroker "H264-1080p-NV12" MFVideoFormat_H264 MFVideoFormat_NV12 DRM_FOURCC_NV12 0x7A (Some MFX_PIPE_MODE_SELECT) 1920 1080 h264Au
runDecodePipeline "Intel-0x7D67" intelBroker "HEVC-4K-P010"    MFVideoFormat_HEVC MFVideoFormat_P010 DRM_FOURCC_P010 0x7A (Some HCP_PIPE_MODE_SELECT) 3840 2160 hevcAu
runDecodePipeline "Intel-0x7D67" intelBroker "VP9-720p-P010"   MFVideoFormat_VP90 MFVideoFormat_P010 DRM_FOURCC_P010 0x7A (Some HCP_PIPE_MODE_SELECT) 1280 720  vp9Au
runDecodePipeline "Intel-0x7D67" intelBroker "AV1-1440p-NV12"  MFVideoFormat_AV01 MFVideoFormat_NV12 DRM_FOURCC_NV12 0x7A (Some AVP_PIPE_MODE_SELECT) 2560 1440 av1Au
runEncodePipeline "Intel-0x7D67" intelBroker intelCtrl "H264-1080p" MFVideoFormat_H264 0x65 1920 1080
runEncodePipeline "Intel-0x7D67" intelBroker intelCtrl "HEVC-1080p" MFVideoFormat_HEVC 0x26 1920 1080

check "Intel 0x7D67: ZERO leaked DPB surfaces & ZERO leaked off-heap buffers"
    (activeLeasedSurfaces intelBroker = 0 && activeBufferCount intelBroker = 0)

// ============================================================================
// TEST 3: AMD VCN 3.0 (1002:73DF Navi 22) — 4 Decode + 2 Encode Zero-Copy!
// ============================================================================
let struct (amdBroker, amdAuth) = createBroker 0x55667799L (makeAmdVcnBackend ())
let amdGrant =
    match mintCodecGrant amdBroker amdAuth 2001 CODEC_MASK_ALL MODE_MASK_BOTH 3840 2160 4 262144 true with
    | CodecOk g -> g | CodecErr e -> failwithf "amdGrant failed: %A" e
let amdCtrl = wireVideoCodecBrokerPort "AMD-VCN30-1002:73DF" amdBroker amdAuth amdGrant (vcnSupportsCodec vcn30)
bindVideoCodecPort amdCtrl.Port

runDecodePipeline "AMD-VCN30-73DF" amdBroker "H264-1080p-NV12" MFVideoFormat_H264 MFVideoFormat_NV12 DRM_FOURCC_NV12 0x6B None 1920 1080 h264Au
runDecodePipeline "AMD-VCN30-73DF" amdBroker "HEVC-4K-P010"    MFVideoFormat_HEVC MFVideoFormat_P010 DRM_FOURCC_P010 0x6B None 3840 2160 hevcAu
runDecodePipeline "AMD-VCN30-73DF" amdBroker "VP9-720p-P010"   MFVideoFormat_VP90 MFVideoFormat_P010 DRM_FOURCC_P010 0x6B None 1280 720  vp9Au
runDecodePipeline "AMD-VCN30-73DF" amdBroker "AV1-1440p-NV12"  MFVideoFormat_AV01 MFVideoFormat_NV12 DRM_FOURCC_NV12 0x6B None 2560 1440 av1Au
runEncodePipeline "AMD-VCN30-73DF" amdBroker amdCtrl "H264-1080p" MFVideoFormat_H264 0x65 1920 1080
runEncodePipeline "AMD-VCN30-73DF" amdBroker amdCtrl "HEVC-1080p" MFVideoFormat_HEVC 0x26 1920 1080

check "AMD VCN 3.0 1002:73DF: BAR2 doorbells rung & ZERO leaked surfaces/buffers"
    (vcnDbWin.WriteCount >= 6 && activeLeasedSurfaces amdBroker = 0 && activeBufferCount amdBroker = 0)

// ============================================================================
// TEST 4: Capability Attenuation & Live Mid-Stream Revocation of VideoCodec/1
// ============================================================================
let struct (revBroker, revAuth) = createBroker 0x99887766L (makeIntelVdboxBackend ())
// Attenuated grant: ONLY H.264 decode, NO HEVC/VP9/AV1, NO encode!
let attenGrant =
    match mintCodecGrant revBroker revAuth 3001 CODEC_MASK_H264 MODE_MASK_DECODE 1920 1080 2 131072 true with
    | CodecOk g -> g | CodecErr e -> failwithf "attenGrant failed: %A" e
let revCtrl = wireVideoCodecBrokerPort "Intel-Attenuated" revBroker revAuth attenGrant (vdboxSupportsCodec intelPlat)
bindVideoCodecPort revCtrl.Port

check "Attenuated grant (H264 decode only): MFTEnumEx(DECODER) returns ONLY 1 MFT" (
    MFTEnumEx gCatDec MFT_ENUM_FLAG_HARDWARE 0L 0L pOutPtr pOutU32 = MF_S_OK && read32 pOutU32 = 1 && (
        mfComRelease (read64 (read64 pOutPtr)) |> ignore
        true))
check "Attenuated grant (decode only): MFTEnumEx(ENCODER) returns 0 MFTs"
    (MFTEnumEx gCatEnc MFT_ENUM_FLAG_HARDWARE 0L 0L pOutPtr pOutU32 = MF_S_OK && read32 pOutU32 = 0)

// Start live H.264 decode stream, decode 1 frame, hold active IMFSample, then REVOKE VideoCodec/1 mid-stream!
let h264InInfo = writeMftTypeInfo MFMediaType_Video MFVideoFormat_H264
MFTEnumEx gCatDec MFT_ENUM_FLAG_HARDWARE h264InInfo 0L pOutPtr pOutU32 |> ignore
let revAct = read64 (read64 pOutPtr)
let pRevMft = allocNativeBuf 8
mfActivateObj revAct gIidTransform pRevMft |> ignore
let revMft = read64 pRevMft
mfMftProcessMsg revMft MFT_MESSAGE_SET_D3D_MANAGER devMgr |> ignore

let pRInMt = allocNativeBuf 8
MFCreateMediaType pRInMt |> ignore
let rInMt = read64 pRInMt
mfAttrSetGuid rInMt gMajorVideo gVidMajorVal |> ignore
mfAttrSetGuid rInMt gSubtype gH264Val |> ignore
mfAttrSetU64 rInMt gFrameSize (packSize64 1920 1080) |> ignore

let pROutMt = allocNativeBuf 8
MFCreateMediaType pROutMt |> ignore
let rOutMt = read64 pROutMt
mfAttrSetGuid rOutMt gMajorVideo gVidMajorVal |> ignore
mfAttrSetGuid rOutMt gSubtype gNv12Val |> ignore
mfAttrSetU64 rOutMt gFrameSize (packSize64 1920 1080) |> ignore

mfMftSetInType revMft 0u rInMt 0u |> ignore
mfMftSetOutType revMft 0u rOutMt 0u |> ignore
mfMftProcessMsg revMft MFT_MESSAGE_NOTIFY_BEGIN_STREAMING 0L |> ignore

let revSid = mfTransformGetSessionId revMft
let struct (rBsPa, rBsKva, rBsDma, rBsGtt) = allocZeroed 65536
writeOffHeapBytes rBsKva 0 h264Au
let rBsH = 9901
let _ = registerOffHeapBuffer revBroker revSid (bufH rBsH) rBsKva rBsPa rBsDma rBsGtt 65536<bytes>
let rInBuf = mfCreateOffHeapBitstreamBuffer rBsH (mfVaOf (kptrRaw rBsKva)) 0 h264Au.Length 65536
let pRInSm = allocNativeBuf 8
MFCreateSample pRInSm |> ignore
let rInSm = read64 pRInSm
mfSampleAddBuf rInSm rInBuf |> ignore

check "Pre-revocation ProcessInput + ProcessOutput succeed with 1 active surface" (
    let outBuf = allocNativeBuf 32
    let pSt = allocNativeBuf 4
    let ok = mfMftProcessIn revMft 0u rInSm 0u = MF_S_OK && mfMftProcessOut revMft 0u 1u outBuf pSt = MF_S_OK && activeLeasedSurfaces revBroker = 1
    let heldSample = read64 (outBuf + 8L)
    // LIVE MID-STREAM REVOCATION OF VideoCodec/1!
    revCtrl.RevokedFlag <- true
    let revokedOk = revokeSession revBroker revAuth revSid
    check "Mid-stream revokeSession succeeds & immediately drops activeSurfaces=0, activeBufs=0"
        (revokedOk && activeLeasedSurfaces revBroker = 0 && activeBufferCount revBroker = 0)
    // Post-revocation ProcessInput & ProcessOutput MUST return MF_E_HW_MFT_FAILED_START_STREAMING (0xC00D3704)!
    check "Post-revocation ProcessInput returns MF_E_HW_MFT_FAILED_START_STREAMING"
        (mfMftProcessIn revMft 0u rInSm 0u = MF_E_HW_MFT_FAILED_START_STREAMING)
    check "Post-revocation ProcessOutput returns MF_E_HW_MFT_FAILED_START_STREAMING"
        (mfMftProcessOut revMft 0u 1u outBuf pSt = MF_E_HW_MFT_FAILED_START_STREAMING)
    check "Post-revocation MFTEnumEx returns 0 hardware MFTs"
        (MFTEnumEx gCatDec MFT_ENUM_FLAG_HARDWARE 0L 0L pOutPtr pOutU32 = MF_S_OK && read32 pOutU32 = 0)
    // Releasing the pre-revocation held sample is clean & idempotent (zero crash, zero leak)
    mfComRelease heldSample |> ignore
    ok)

mfComRelease rInSm |> ignore
mfComRelease rInBuf |> ignore
mfComRelease rInMt |> ignore
mfComRelease rOutMt |> ignore
mfComRelease revMft |> ignore
mfComRelease revAct |> ignore
mfComRelease devMgr |> ignore
releaseD3dComPtr d3dCtx |> ignore
releaseD3dComPtr d3dDev |> ignore
check "MFShutdown succeeds cleanly" (MFShutdown () = MF_S_OK)

check "Post-revocation 100% resource cleanup: activeSurfaces=0, activeBufs=0"
    (activeLeasedSurfaces revBroker = 0 && activeBufferCount revBroker = 0)

// ============================================================================
// TEST 5: Final Zero-Copy Telemetry Proof Across ALL Brokers & MF Layer
// ============================================================================
let tIntel = telemetrySnapshot intelBroker
let tAmd = telemetrySnapshot amdBroker
let tRev = telemetrySnapshot revBroker
let tMf = mfTelemetry ()

check "PROOF: bsCopies=0, pxCopies=0 across Intel VDBOX + AMD VCN 3.0 + Revocation + MF layer"
    (tIntel.BitstreamCopies = 0L && tIntel.PixelCopies = 0L
     && tAmd.BitstreamCopies = 0L && tAmd.PixelCopies = 0L
     && tRev.BitstreamCopies = 0L && tRev.PixelCopies = 0L
     && tMf.BitstreamCopies = 0L && tMf.PixelCopies = 0L)
check "PROOF: 8 decodes + 4 encodes + 8 GPU surface imports + revoked rejects verified"
    (tIntel.FramesDecoded = 4L && tIntel.FramesEncoded = 2L && tIntel.GpuSurfaceImports = 4L
     && tAmd.FramesDecoded = 4L && tAmd.FramesEncoded = 2L && tAmd.GpuSurfaceImports = 4L
     && tMf.DecodeCalls = 9L && tMf.EncodeCalls = 4L && tMf.GpuSurfaceImports = 9L
     && tMf.LeasesReleasedOnComDrop >= 8L && tMf.RevokedRejects >= 2L)

printfn "=== NT-MFPLAT-CODEC END-TO-END FSI TEST SUMMARY: %d passed, %d failed ===" passed failed
printfn "  Intel VDBOX (0x7D67):    decoded=%d encoded=%d gpuImports=%d bsCopies=%d pxCopies=%d activeSurfaces=%d activeBufs=%d"
    tIntel.FramesDecoded tIntel.FramesEncoded tIntel.GpuSurfaceImports tIntel.BitstreamCopies tIntel.PixelCopies (activeLeasedSurfaces intelBroker) (activeBufferCount intelBroker)
printfn "  AMD VCN 3.0 (1002:73DF): decoded=%d encoded=%d gpuImports=%d bsCopies=%d pxCopies=%d activeSurfaces=%d activeBufs=%d"
    tAmd.FramesDecoded tAmd.FramesEncoded tAmd.GpuSurfaceImports tAmd.BitstreamCopies tAmd.PixelCopies (activeLeasedSurfaces amdBroker) (activeBufferCount amdBroker)
printfn "  Revocation & Security:   revokedRejects=%d leasesAutoReleased=%d activeSurfaces=%d activeBufs=%d"
    tMf.RevokedRejects tMf.LeasesReleasedOnComDrop (activeLeasedSurfaces revBroker) (activeBufferCount revBroker)
printfn "  MF Bridge Telemetry:     decodeCalls=%d encodeCalls=%d dxgiBufs=%d gpuImports=%d bsCopies=%d pxCopies=%d liveCom=%d"
    tMf.DecodeCalls tMf.EncodeCalls tMf.DxgiBuffersCreated tMf.GpuSurfaceImports tMf.BitstreamCopies tMf.PixelCopies tMf.LiveComObjects
if failed > 0 then exit 1
