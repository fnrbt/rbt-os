[<AutoOpen>]
module EncVdenc

// Gen12 ADL-S low-power AVC: one CABAC slice per picture, constant QP,
// one short-term reference. Packet layout/order from Gen12 iHD CQP I/P
// programming and models/gpu/Core/Media/Vdbox.fs. No HuC BRC or SFC needed.
// CPU writes only NV12 pixels and AVC headers; VCS writes all slice data.
[<Struct; RawOverlay>]
type private VdSession =
    { mutable Reply: int
      mutable Client: int
      mutable GtOwner: int
      mutable Batch: int
      mutable Pictures: int
      mutable Output: int
      mutable BatchCpu: KPtr
      mutable InputCpu: KPtr
      mutable OutputCpu: KPtr
      mutable BatchVa: GpuVa
      mutable InputVa: GpuVa
      mutable OutputVa: GpuVa
      mutable Pitch: int
      mutable UvRow: int
      mutable PictureBytes: int
      mutable OutputCap: int
      mutable RefIndex: int }

// The encoder service reserves this region in its per-session state page.
// The AVC header writer uses only the scalar/pointer fields of its context.
let private vdHeader (s: KPtr) = kAdd s 128<bytes>
let private vdPage (n: int) = (n + 4095) &&& ~~~4095
let private vdStatus = 4080<bytes>  // byte count, slice count, error flag

// Keep the buffer in the encoder's capability table for CPU access, and
// lend the GT server a DMA lookup reference for as long as the VM is bound.
let private vdBoNew (n: int) (owner: int) =
    let h = bufAlloc n
    if h = 0 then 0
    elif bufIsContig h <> 1 then
        bufRelease h
        0
    else
        kZero (bufAddrPtr h) (bufCap h * 1<bytes>)
        let bo = boFromBuf gtDev h (BO_SYS ||| BO_CPU_ACCESS)
        if bo = 0 then
            bufRelease h
            0
        elif bufShareTo h owner = 0 then
            boRelease bo
            0
        else bo

let private vdBoFree (bo: int) (owner: int) =
    if bo > 0 then
        let h = boBuf bo
        bufReclaim h owner
        bufRelease h
        boCpuUnmap bo
        boRelease bo

let vdClose (s: KPtr) =
    let mutable v = kStruct<VdSession> s
    if v.Client > 0 then gttClose v.Reply v.Client |> ignore
    vdBoFree v.Batch v.GtOwner
    vdBoFree v.Pictures v.GtOwner
    vdBoFree v.Output v.GtOwner
    if v.Reply > 0 then ringFree v.Reply

let vdOpen (s: KPtr) (w: int) (h: int) (qp: int) (gop: int) (fpsN: int) (fpsD: int) (outCap: int) =
    // A live capture grant follows GT spawn. Serialize with GT init through
    // its request ring before sampling the engine capability.
    if gtReqRing = 0 then -2
    else
        let mutable v = kStruct<VdSession> s
        v.Reply <- gtcRingNew ()
        if v.Reply <= 0 then -4
        else
            v.Client <- gttOpen v.Reply
            if gtVcsAvailable () = 0 then -2
            elif v.Client <= 0 then -4
            else
                // The mapped picture BO contains source, recon0, and recon1.
                // All three have the same linear NV12 pitch and UV offset.
                v.Pitch <- (w + 63) &&& ~~~63
                v.UvRow <- (h + 31) &&& ~~~31
                v.PictureBytes <- vdPage (v.Pitch * (v.UvRow + h264CodedH h / 2))
                v.OutputCap <- outCap
                v.GtOwner <- procSerialOf gtProcPid
                v.Batch <- vdBoNew 4096 v.GtOwner
                v.Pictures <- vdBoNew (v.PictureBytes * 3) v.GtOwner
                v.Output <- vdBoNew (vdPage outCap) v.GtOwner
                if v.Batch <= 0 || v.Pictures <= 0 || v.Output <= 0 then -4
                else
                    v.BatchCpu <- boCpuMap v.Batch
                    v.InputCpu <- boCpuMap v.Pictures
                    v.OutputCpu <- boCpuMap v.Output
                    if kIsNull v.BatchCpu || kIsNull v.InputCpu || kIsNull v.OutputCpu then -4
                    else
                        v.BatchVa <- gttMap v.Reply v.Client v.Batch
                        v.InputVa <- gttMap v.Reply v.Client v.Pictures
                        v.OutputVa <- gttMap v.Reply v.Client v.Output
                        if int64 v.BatchVa = 0L || int64 v.InputVa = 0L || int64 v.OutputVa = 0L then -4
                        else
                            h264Init (vdHeader s) w h qp gop fpsN fpsD
                            0

let vdSource (s: KPtr) = (kStruct<VdSession> s).InputCpu
let vdPitch (s: KPtr) = (kStruct<VdSession> s).Pitch
let vdUvOffset (s: KPtr) =
    let mutable v = kStruct<VdSession> s
    (v.Pitch * v.UvRow) * 1<bytes>
let vdForceIdr (s: KPtr) = h264ForceIdr (vdHeader s)
let vdNextIsIdr (s: KPtr) = h264NextIsIdr (vdHeader s)

let private vdDw (p: KPtr) (i: int) (v: int) = kWr32 p ((4 * i) * 1<bytes>) v
let private vdAddr (p: KPtr) (i: int) (va: GpuVa) =
    vdDw p i (int (int64 va &&& 0xFFFFFFFFL))
    vdDw p (i + 1) (int (int64 va >>> 32))
let private vdSkip (p: KPtr) (dwords: int) = kAdd p ((4 * dwords) * 1<bytes>)
let private vdCmd (p: KPtr) (op: int) (dwords: int) =
    kZero p ((4 * dwords) * 1<bytes>)
    vdDw p 0 (op ||| max 0 (dwords - 2))
    vdSkip p dwords

let private vdMfxSurface (p: KPtr) (id: int) (dims: int) (pitch: int) (uvRow: int) =
    let next = vdCmd p 0x70010000 6 // MFX_SURFACE_STATE, linear interleaved NV12
    vdDw p 1 id
    vdDw p 2 dims
    vdDw p 3 (0x48000000 ||| ((pitch - 1) <<< 3))
    vdDw p 4 uvRow
    vdDw p 5 uvRow
    next

let private vdInputSurface (p: KPtr) (op: int) (dims: int) (pitch: int) (uvRow: int) =
    let next = vdCmd p op 6 // VDENC_{SRC,REF}_SURFACE_STATE, linear NV12
    vdDw p 2 dims
    vdDw p 3 (0x20000000 ||| ((pitch - 1) <<< 3))
    vdDw p 4 uvRow
    vdDw p 5 uvRow
    next

let private vdInsert (p: KPtr) (bits: int) (flags: int) =
    let dwords = (bits + 31) / 32 + 2
    vdDw p 0 (0x70480000 ||| (dwords - 2)) // MFX_PAK_INSERT_OBJECT
    vdDw p 1 (flags ||| ((((bits - 1) % 32) + 1) <<< 8))
    vdSkip p dwords

let private vdStatusStore (p: KPtr) (reg: int) (va: GpuVa) =
    vdDw p 0 0x12080002 // MI_STORE_REGISTER_MEM with CS-relative register
    vdDw p 1 reg
    vdAddr p 2 va
    vdSkip p 4

let private vdBuild (s: KPtr) (idr: int) =
    let mutable v = kStruct<VdSession> s
    let e = vdHeader s
    let qp = eGet e ENC_QP
    let mw = eGet e ENC_MBW
    let mh = eGet e ENC_MBH
    let dims = ((eGet e ENC_VW - 1) <<< 4) ||| ((eGet e ENC_VH - 1) <<< 18)
    let coded = ((eGet e ENC_W - 1) <<< 4) ||| ((eGet e ENC_H - 1) <<< 18)
    let recon = gpuVaAdd v.InputVa ((1 + (1 - v.RefIndex)) * v.PictureBytes * 1<bytes>)
    let reference = gpuVaAdd v.InputVa ((1 + v.RefIndex) * v.PictureBytes * 1<bytes>)
    let batch = v.BatchCpu
    let mutable p = batch
    p <- vdCmd p 0x68000100 1 // MFX_WAIT
    let q = p
    p <- vdCmd q 0x70000000 5 // MFX_PIPE_MODE_SELECT: AVC, encode, VDEnc, post-deblock output
    vdDw q 1 0x000222d2
    p <- vdCmd p 0x68000100 1
    p <- vdMfxSurface p 0 coded v.Pitch v.UvRow
    p <- vdMfxSurface p 4 dims v.Pitch v.UvRow
    let q = p
    p <- vdCmd q 0x70020000 68 // MFX_PIPE_BUF_ADDR_STATE
    vdAddr q 1 recon
    vdAddr q 4 recon
    vdAddr q 7 v.InputVa
    if idr = 0 then vdAddr q 19 reference
    let q = p
    p <- vdCmd q 0x70030000 26 // MFX_IND_OBJ_BASE_ADDR_STATE: PAK-BSE base and upper bound
    vdAddr q 21 v.OutputVa
    vdAddr q 24 (gpuVaAdd v.OutputVa (vdPage v.OutputCap * 1<bytes>))
    let q = p
    p <- vdCmd q 0x70800000 6 // VDENC_PIPE_MODE_SELECT
    vdDw q 1 0x012200a2
    vdDw q 2 0x002b030a
    vdDw q 3 0x07000303
    p <- vdInputSurface p 0x70810000 (dims ||| 8) v.Pitch v.UvRow
    p <- vdInputSurface p 0x70820000 coded v.Pitch v.UvRow
    let q = p
    p <- vdCmd q 0x70840000 71 // VDENC_PIPE_BUF_ADDR_STATE
    vdAddr q 10 v.InputVa
    if idr = 0 then vdAddr q 22 reference
    let q = p
    p <- vdCmd q 0x71000000 21 // MFX_AVC_IMG_STATE: CABAC, 4x4 transform, no chroma QP offset
    vdDw q 1 (mw * mh)
    vdDw q 2 ((mw - 1) ||| ((mh - 1) <<< 16))
    vdDw q 3 0x2000
    vdDw q 4 0x1594
    let q = p
    p <- vdCmd q 0x70850000 35 // VDENC_IMG_STATE
    vdDw q 1 0xc0
    if idr = 0 then vdDw q 2 0x00200000
    vdDw q 3 (mw <<< 16)
    vdDw q 4 (if idr = 1 then 0x708a0000 else 0x70ae3000)
    vdDw q 5 ((mh - 1) ||| (if idr = 1 then 0x00010000 else 0x20030000))
    vdDw q 6 (mh - 1)
    vdDw q 14 qp // QpPrimeY
    if idr = 0 then
        let q = p
        p <- vdCmd q 0x71040000 10 // MFX_AVC_REF_IDX_STATE: L0[0] -> frame store 0, rest invalid
        vdDw q 2 0x80808000
        for i = 3 to 9 do vdDw q i 0x80808080
    let q = p
    p <- vdCmd q 0x71030000 11 // MFX_AVC_SLICE_STATE: whole picture, deblock enabled
    vdDw q 1 (if idr = 1 then 2 else 0)
    if idr = 0 then vdDw q 2 0x00010000
    vdDw q 3 (qp <<< 16)
    vdDw q 5 (mh <<< 16)
    vdDw q 6 0x000b3000

    // SPS and PPS are already escaped by the shared Annex-B header writer.
    // The slice insert instead ends at its exact bit count; PAK does CABAC
    // alignment and emulation prevention across the header/data boundary.
    if idr = 1 then
        let dst = vdSkip p 2
        kZero dst 128<bytes>
        ePtrSet e ENC_OUT dst
        eSet e ENC_OCAP 128
        eSet e ENC_OPOS 0
        eSet e ENC_FNUM 0
        h264WriteSps e true
        h264WritePps e true
        p <- vdInsert p (8 * eGet e ENC_OPOS) 0
    let dst = vdSkip p 2
    kZero dst 16<bytes>
    ePtrSet e ENC_OUT dst
    eSet e ENC_OCAP 16
    eSet e ENC_OPOS 0
    eSet e ENC_ISP (1 - idr)
    h264WriteSliceHeader e idr true
    let n = eGet e ENC_OPOS
    let pending = eGet e ENC_NACC
    if pending <> 0 then kWr8 dst (n * 1<bytes>) (eGet e ENC_ACC <<< (8 - pending))
    p <- vdInsert p (8 * n + pending) 0x405c // SliceHeader, LastHeader, EndOfSlice, EP after prefix+NAL

    let q = p
    p <- vdCmd q 0x70880000 3 // VDENC_WEIGHTSOFFSETS_STATE: unity weights
    vdDw q 1 0x00010001
    vdDw q 2 1
    let q = p
    p <- vdCmd q 0x70870000 27 // VDENC_WALKER_STATE: start at (0,0), end at (0,mh)
    vdDw q 2 mh
    vdDw q 5 (16 * mw - 1)
    vdDw q 13 0x3f400000
    vdDw q 15 0x003f3f3f
    let q = p
    p <- vdCmd q 0x77800000 2 // VD_PIPELINE_FLUSH: wait for VDEnc/MFX
    vdDw q 1 0x0002001a
    p <- vdCmd p 0x13000080 4 // MI_FLUSH_DW: video pipeline cache
    let status = gpuVaAdd v.BatchVa vdStatus
    p <- vdStatusStore p 0x8a0 status // MFC_BITSTREAM_BYTECOUNT_FRAME
    p <- vdStatusStore p 0x954 (gpuVaAdd status 4<bytes>) // MFC_AVC_NUM_SLICES
    p <- vdStatusStore p 0x800 (gpuVaAdd status 8<bytes>) // MFX_ERROR_FLAG
    vdDw p 0 0x05000000 // MI_BATCH_BUFFER_END

let vdEncode (s: KPtr) (idr: int) =
    let mutable v = kStruct<VdSession> s
    let e = vdHeader s
    vdBuild s idr
    let status = kAdd v.BatchCpu vdStatus
    vdDw status 0 0
    vdDw status 1 0
    vdDw status 2 -1
    boCpuFlush v.Pictures
    boCpuFlush v.Batch
    let f = gttExec v.Reply v.Client GT_VCS v.Batch v.BatchVa v.Pictures v.Output
    if f <= 0 || gttWait v.Reply f <> 1 then 0
    else
        let n = kRd32 status 0<bytes>
        if n <= 0 || n > v.OutputCap || kRd32 status 4<bytes> <> 1 || kRd32 status 8<bytes> <> 0 then 0
        else
            let b = bufAlloc n
            if b <= 0 then 0
            else
                kCopy (bufAddrPtr b) v.OutputCpu (n * 1<bytes>)
                bufSetLen b n
                v.RefIndex <- 1 - v.RefIndex
                let since = eGet e ENC_SINCE + 1
                eSet e ENC_SINCE (if since >= eGet e ENC_GOP then 0 else since)
                if idr = 1 then eSet e ENC_IDRID ((eGet e ENC_IDRID + 1) &&& 0xFFFF)
                eSet e ENC_FNUM ((eGet e ENC_FNUM + 1) &&& 15)
                b

// Zero-copy VDBOX encode batch hook: delegates directly to IntelVdboxDecode's
// zero-copy VDEnc batch builder referencing off-heap NV12 input & output BufH
// GttVas directly without CPU staging copies.
let vdBuildZeroCopyBatch (deviceId: int) (batchKva: KPtr) (batchCap: int<bytes>) (job: IntelVdboxDecode.VdboxEncodeJob) =
    match IntelVdboxDecode.vdboxPlatformForDevice deviceId with
    | None -> VideoCodecWire.CodecErr VideoCodecWire.HardwareUnsupported
    | Some plat -> IntelVdboxDecode.buildAvcEncodeBatchZeroCopy plat batchKva batchCap job
