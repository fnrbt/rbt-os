/// Gen12 (Xe-LP, ADL-S / ADL-P) VDBox AVC encode: the MFX + VDEnc state the
/// video command streamer latches, MFX_PAK_INSERT_OBJECT bitstream assembly,
/// the slice encode started by VDENC_WALKER_STATE (AvcEnc), reconstructed
/// picture output and the MFC status registers.
///
/// Field layouts: intel-media-driver 26.1.2 mhw_vdbox_mfx_hwcmd_g12_X.h and
/// mhw_vdbox_vdenc_hwcmd_g12_X.h (the programming the Linux iHD driver
/// emits).  What the model derives instead of reproducing silicon bit-exactly
/// is listed in models/gpu/Core/Media/DERIVED.md.
module FakeGpu.Media.Vdbox

open System
open System.IO
open FakeGpu
open FakeGpu.Ppgtt
open FakeGpu.Media.AvcBits
open FakeGpu.Media.AvcEnc
open FakeGpu.Media.AvcHdr

// ------------------------------------------------------------------ trace ----

/// FAKEGPU_MEDIA_TRACE=FILE: every command executed on a video engine
/// (name, location and dwords), plus model events.  Off by default.
module Trace =
    let private path = Environment.GetEnvironmentVariable "FAKEGPU_MEDIA_TRACE"
    let enabled = not (String.IsNullOrEmpty path)
    let mutable private w : StreamWriter = null
    let mutable private lines = 0
    let line (s: string) =
        if enabled && lines < 200000 then
            if isNull w then w <- new StreamWriter(path, true, AutoFlush = true)
            w.WriteLine s
            lines <- lines + 1
    let cmd (eng: string) (where: string) (addr: uint64) (name: string) (c: uint32[]) (len: int) =
        if enabled then
            let sb = Text.StringBuilder()
            sb.Append(eng).Append(' ').Append(where).Append(" 0x").Append(addr.ToString("x"))
              .Append(' ').Append(if isNull name then "?" else name).Append(" len=").Append(len).Append(':') |> ignore
            for i in 0 .. len - 1 do sb.Append(' ').Append(c.[i].ToString("x8")) |> ignore
            line (sb.ToString())

// ---------------------------------------------------------------- surfaces ----

/// A planar 4:2:0 8-bit surface (NV12) as MFX_SURFACE_STATE / VDENC surface
/// state fields describe it.
type Surf =
    { Width: int
      Height: int
      Pitch: int
      Tiled: bool
      /// TileWalk: true = Y-major (TileY), false = X-major (TileX).
      YMajor: bool
      Format: int
      /// Row of the interleaved UV plane.
      YOffCb: int }

let private noSurf = { Width = 0; Height = 0; Pitch = 0; Tiled = false; YMajor = false; Format = -1; YOffCb = 0 }

/// MFX_SURFACE_STATE DW2..DW4.
let private mfxSurf (c: uint32[]) =
    { Width = int ((c.[2] >>> 4) &&& 0x3FFFu) + 1
      Height = int ((c.[2] >>> 18) &&& 0x3FFFu) + 1
      Tiled = c.[3] &&& 2u <> 0u
      YMajor = c.[3] &&& 1u <> 0u
      Pitch = int ((c.[3] >>> 3) &&& 0x1FFFFu) + 1
      Format = int (c.[3] >>> 28)
      YOffCb = int (c.[4] &&& 0x7FFFu) }

/// VDENC_Surface_State_Fields (4 dwords starting at c.[i]).
let private vdencSurf (c: uint32[]) (i: int) =
    { Width = int ((c.[i] >>> 4) &&& 0x3FFFu) + 1
      Height = int ((c.[i] >>> 18) &&& 0x3FFFu) + 1
      Tiled = c.[i + 1] &&& 2u <> 0u
      YMajor = c.[i + 1] &&& 1u <> 0u
      Pitch = int ((c.[i + 1] >>> 3) &&& 0x1FFFFu) + 1
      Format = int (c.[i + 1] >>> 27)
      YOffCb = int (c.[i + 2] &&& 0x7FFFu) }

/// Byte offset of (x, y) in a surface (gen12 legacy TileY / TileX / linear).
let private offs (s: Surf) (x: int) (y: int) =
    if not s.Tiled then y * s.Pitch + x
    elif s.YMajor then
        (y >>> 5) * (s.Pitch * 32) + (x >>> 7) * 4096 + ((x &&& 127) >>> 4) * 512 + (y &&& 31) * 16 + (x &&& 15)
    else
        (y >>> 3) * (s.Pitch * 8) + (x >>> 9) * 4096 + (y &&& 7) * 512 + (x &&& 511)

/// Bytes spanned by the luma plane plus the UV plane.
let private span (s: Surf) =
    let rows = s.YOffCb + (s.Height + 1) / 2
    let rows = if s.Tiled then (rows + 31) &&& ~~~31 else rows
    s.Pitch * rows

/// Read an NV12 surface into a Pic of w x h (MB-aligned); samples beyond the
/// surface are edge-replicated.
let private readPic (mem: GtMem) (space: Space) (va: uint64) (s: Surf) (w: int) (h: int) =
    let buf = Array.zeroCreate<byte> (span s)
    mem.Read(space, va, buf, 0, buf.Length) |> ignore
    let p = Pic(w, h)
    let sw, sh = min s.Width w, min s.Height h
    for y in 0 .. h - 1 do
        let yy = min y (sh - 1)
        for x in 0 .. w - 1 do
            p.Y.[y * w + x] <- buf.[offs s (min x (sw - 1)) yy]
    let cw, ch = w / 2, h / 2
    let scw, sch = max 1 (sw / 2), max 1 (sh / 2)
    for y in 0 .. ch - 1 do
        let yy = s.YOffCb + min y (sch - 1)
        for x in 0 .. cw - 1 do
            let o = offs s (2 * min x (scw - 1)) yy
            p.Cb.[y * cw + x] <- buf.[o]
            p.Cr.[y * cw + x] <- buf.[o + 1]
    p

/// Write a Pic into an NV12 surface (clipped to the surface size).
let private writePic (mem: GtMem) (space: Space) (va: uint64) (s: Surf) (p: Pic) =
    let buf = Array.zeroCreate<byte> (span s)
    mem.Read(space, va, buf, 0, buf.Length) |> ignore
    let w, h = min s.Width p.W, min s.Height p.H
    for y in 0 .. h - 1 do
        for x in 0 .. w - 1 do buf.[offs s x y] <- p.Y.[y * p.W + x]
    let cw = p.W / 2
    for y in 0 .. h / 2 - 1 do
        for x in 0 .. w / 2 - 1 do
            let o = offs s (2 * x) (s.YOffCb + y)
            buf.[o] <- p.Cb.[y * cw + x]
            buf.[o + 1] <- p.Cr.[y * cw + x]
    mem.Write(space, va, buf, 0, buf.Length) |> ignore

// ------------------------------------------------------------------- state ----

/// The picture being encoded (from the first slice until IsLastSlice).
type FrameCtx(fs: FrameState, src: Pic, recon: Pic, refs: Pic[]) =
    member _.Fs = fs
    member _.Src = src
    member _.Recon = recon
    member _.Refs = refs
    member val Slices = 0 with get, set
    member val Bins = 0 with get, set
    member val SliceBytes = 0 with get, set

/// VDBox front-end state of one video engine (context state on real HW;
/// iHD re-emits all of it for every picture).
type VState() =
    member val PipeMode = 0u with get, set
    member val MfxSurf : Surf[] = Array.create 16 noSurf
    member val PipeBuf : uint32[] = Array.zeroCreate 68 with get, set
    member val IndObj : uint32[] = Array.zeroCreate 26 with get, set
    member val Img : uint32[] = Array.zeroCreate 40 with get, set
    member val Slice : uint32[] = Array.zeroCreate 12 with get, set
    member val RefIdx : uint32[][] = [| Array.zeroCreate 9; Array.zeroCreate 9 |]
    member val VSrc = noSurf with get, set
    member val VRef = noSurf with get, set
    member val VPipeBuf : uint32[] = Array.zeroCreate 100 with get, set
    member val VdencMode = 0u with get, set
    /// Bitstream assembly: bits inserted and coded since the last flush, and
    /// the write position in the PAK-BSE buffer.
    member val Out = BitWriter() with get, set
    member val Cursor = 0 with get, set
    member val SeBits = 0L with get, set
    member val QpSum = 0 with get, set
    member val Frame : obj = null with get, set
    member val Frames = 0L with get, set
    member val SlicesDone = 0L with get, set
    /// VDENC_IMG_STATE QpPrimeY of the current picture (-1: none latched)
    member val VImgQp = -1 with get, set
    member val Sps = System.Collections.Generic.Dictionary<int, Sps>()
    member val Pps = System.Collections.Generic.Dictionary<int, Pps>()
    member val Huc = FakeGpu.Media.Huc.HState()

/// Result for the CS.
type Outcome = FakeGpu.Compute.Outcome

let private addr48 (lo: uint32) (hi: uint32) = ((uint64 (hi &&& 0xFFFFu) <<< 32) ||| uint64 lo) &&& ~~~0x3FUL

// MFC status registers (offsets from the VDBox engine base; mhw_mmio_g12.h).
let private MFC_BITSTREAM_BYTECOUNT_FRAME = 0x8A0
let private MFC_BITSTREAM_SE_BITCOUNT_FRAME = 0x8A4
let private MFC_IMAGE_STATUS_MASK = 0x8B4
let private MFC_IMAGE_STATUS_CTRL = 0x8B8
let private MFC_QP_STATUS_COUNT = 0x8BC
let private MFC_BITSTREAM_BYTECOUNT_SLICE = 0x8D0
let private MFC_AVC_NUM_SLICES = 0x954
let private MFX_ERROR_FLAG = 0x800
let private MFX_MB_COUNT = 0x868

/// Flush the completed bytes of the assembly buffer to the PAK-BSE buffer.
let private flushOut (st: VState) (mem: GtMem) (space: Space) =
    let b = st.Out.Bytes
    if b.Count > 0 then
        let bse = addr48 st.IndObj.[21] st.IndObj.[22]
        let upper = addr48 st.IndObj.[24] st.IndObj.[25]
        let arr = b.ToArray()
        let n =
            if upper > bse then int (min (uint64 arr.Length) (max 0UL (upper - bse - uint64 st.Cursor)))
            else arr.Length
        if n > 0 then mem.Write(space, bse + uint64 st.Cursor, arr, 0, n) |> ignore
        st.Cursor <- st.Cursor + arr.Length
        b.Clear()

/// Exp-Golomb read helper over a byte array at a bit position.
/// The QP the PAK codes the picture with: in VDEnc mode VDEnc decides the
/// macroblock QP from VDENC_IMG_STATE QpPrimeY (which HuC BRC rewrites per
/// frame); in MFX-only mode the slice state's SliceQuantizationParameter.
let private codedQp (st: VState) =
    if st.VdencMode <> 0u && st.VImgQp >= 0 then st.VImgQp
    else int ((st.Slice.[3] >>> 16) &&& 0x3Fu)

/// MFX_PAK_INSERT_OBJECT: append the inline data (DataBitsInLastDW bits of
/// the last dword) to the bitstream, emulation-prevented from byte
/// SkipEmulByteCount on when EmulationFlag is set.  SPS / PPS inserts are
/// parsed and kept.  A slice-header insert (SliceHeaderIndicator, VDEnc mode)
/// is re-emitted with the hardware's first_mb_in_slice (the slice state's
/// start; iHD packs 0 for VDEnc) and slice_qp_delta (the QP the PAK codes,
/// which HuC BRC chooses after the driver packed the header).
let private insert (st: VState) (mem: GtMem) (space: Space) (c: uint32[]) (len: int) (log: string -> unit) =
    let f = c.[1]
    if f &&& 1u <> 0u then
        st.Out.Bytes.Clear()
        st.Cursor <- 0
    let nDw = len - 2
    let lastBits = let b = int ((f >>> 8) &&& 0x3Fu) in if b = 0 then 32 else b
    let byteOff = int ((f >>> 16) &&& 3u)
    let data = Array.zeroCreate<byte> (4 * max 0 nDw)
    for i in 0 .. nDw - 1 do
        // dword payload in stream order: the driver copies bytes, so byte 0
        // of the dword (little-endian memory) is the first stream byte
        let v = c.[2 + i]
        data.[4 * i] <- byte v
        data.[4 * i + 1] <- byte (v >>> 8)
        data.[4 * i + 2] <- byte (v >>> 16)
        data.[4 * i + 3] <- byte (v >>> 24)
    let totalBits = if nDw = 0 then 0 else 32 * (nDw - 1) + lastBits
    let startBit = 8 * byteOff
    let emul = f &&& 8u <> 0u
    let skip = int ((f >>> 4) &&& 0xFu)
    let w = st.Out
    w.Ep <- emul
    w.EpSkip <- if emul then skip else 0
    let copy (a: int) (b: int) = for i in a .. b - 1 do w.Bit(int (data.[i >>> 3] >>> (7 - (i &&& 7))) &&& 1)
    // locate the NAL header after a start code (none: raw payload)
    let r = BitReader(data, startBit, totalBits)
    let mutable zeros = 0
    let mutable found = false
    while not found && r.Left >= 8 do
        let b = r.U 8
        if b = 1 && zeros >= 2 then found <- true
        zeros <- (if b = 0 then zeros + 1 else 0)
    let nalPos = r.Pos
    let nal = if found && r.Left >= 8 then r.U 8 else -1
    let nalType, refIdc = nal &&& 0x1F, (nal >>> 5) &&& 3
    let hdrEnd = nalPos + 8
    // parameter sets (every NAL of the insert): remembered for slice-header parsing
    let byteAt (bit: int) = BitReader(data, bit, bit + 8).U 8
    let nBytes = (totalBits - startBit) / 8
    let starts =
        [ for k in 2 .. nBytes - 2 do
            if byteAt (startBit + 8 * k) = 1 && byteAt (startBit + 8 * (k - 1)) = 0 && byteAt (startBit + 8 * (k - 2)) = 0 then
                yield k + 1 ]                                // byte index of the NAL header
    starts |> List.iteri (fun idx k ->
        let t = byteAt (startBit + 8 * k) &&& 0x1F
        if t = 7 || t = 8 then
            let stop = if idx + 1 < starts.Length then starts.[idx + 1] - 3 else nBytes
            let raw = Array.init (max 0 (stop - k - 1)) (fun m -> byte (byteAt (startBit + 8 * (k + 1 + m))))
            let rbsp = if emul then raw else unescape raw
            if t = 7 then (match parseSps rbsp with Some x -> st.Sps.[x.Id] <- x | None -> log "media: SPS insert not parsed")
            else (match parsePps rbsp with Some x -> st.Pps.[x.Id] <- x | None -> log "media: PPS insert not parsed"))
    let isSliceHdr = f &&& (1u <<< 14) <> 0u && st.VdencMode <> 0u && nal >= 0 && (nalType = 1 || nalType = 5)
    if isSliceHdr then
        // VDEnc PAK: first_mb_in_slice and slice_qp_delta are the hardware's
        let first = int (st.Slice.[4] &&& 0x7FFFu)
        let first = if first = 0 then int ((st.Slice.[4] >>> 24) &&& 0xFFu) * int ((st.Img.[2] &&& 0xFFu) + 1u) + int ((st.Slice.[4] >>> 16) &&& 0xFFu) else first
        let spsOf k = match st.Sps.TryGetValue k with | true, v -> Some v | _ -> None
        let ppsOf k = match st.Pps.TryGetValue k with | true, v -> Some v | _ -> None
        copy startBit hdrEnd
        match locateQp data hdrEnd totalBits nalType refIdc spsOf ppsOf with
        | Some pos ->
            let pps = (ppsOf pos.PpsId).Value
            w.Ue first
            copy (hdrEnd + pos.FirstMbEnd) (hdrEnd + pos.QpStart)
            w.Se (codedQp st - pps.PicInitQp)
            // the rest of the header; a packed header's trailing bits are its
            // cabac_alignment_one_bits, which the PAK re-emits after the header
            copy (hdrEnd + pos.QpEnd) (hdrEnd + pos.HdrEnd)
            if not pps.Cabac then copy (hdrEnd + pos.HdrEnd) totalBits
        | None ->
            log "media: slice header not parsed (no SPS/PPS seen); only first_mb_in_slice patched"
            let r2 = BitReader(data, hdrEnd, totalBits)
            r2.Ue() |> ignore
            w.Ue first
            copy r2.Pos totalBits
    else copy startBit totalBits
    w.EpSkip <- 0
    if w.ByteAligned then flushOut st mem space

/// Encode one slice (VDENC_WALKER_STATE in VDEnc mode).
let private encodeSlice (g: Gpu) (st: VState) (mem: GtMem) (space: Space) (base': int) (log: string -> unit) : Outcome =
    let img, sl = st.Img, st.Slice
    let wMb = int (img.[2] &&& 0xFFu) + 1
    let hMb = int ((img.[2] >>> 16) &&& 0xFFu) + 1
    let wPx, hPx = 16 * wMb, 16 * hMb
    let sliceType = int (sl.[1] &&& 0xFu)
    let kind =
        match sliceType with
        | 2 | 7 | 4 | 9 -> Some SliceI                       // I (and SI coded as I)
        | 0 | 5 | 3 | 8 -> Some SliceP
        | _ -> None
    match kind with
    | None -> Compute.Unsupported ($"AVC encode slice_type {sliceType} (B slices)")
    | Some kind ->
    let qp = codedQp st
    let first = int ((sl.[4] >>> 24) &&& 0xFFu) * wMb + int ((sl.[4] >>> 16) &&& 0xFFu)
    let next = int ((sl.[5] >>> 16) &&& 0x1FFu) * wMb + int (sl.[5] &&& 0x1FFu)
    let last = sl.[6] &&& (1u <<< 19) <> 0u
    let endMb = if last || next <= first then wMb * hMb else min (wMb * hMb) next
    let cabac = img.[4] &&& (1u <<< 7) <> 0u
    let sext (v: uint32) (bits: int) = let s = 32 - bits in (int (v <<< s)) >>> s
    let cqo = sext ((img.[3] >>> 16) &&& 0x1Fu) 5
    let cqo2 = sext ((img.[3] >>> 24) &&& 0x1Fu) 5
    let cfg =
        { Kind = kind
          Qp = qp
          FirstMb = first
          EndMb = endMb
          Cabac = cabac
          CabacInitIdc = int ((sl.[3] >>> 24) &&& 3u)
          DisableDbk = int ((sl.[3] >>> 27) &&& 3u)
          AlphaOffsetDiv2 = sext (sl.[3] &&& 0xFu) 4
          BetaOffsetDiv2 = sext ((sl.[3] >>> 8) &&& 0xFu) 4
          NumRefL0 = max 1 (int ((sl.[2] >>> 16) &&& 0x3Fu))
          ChromaQpOffset = cqo
          ChromaQpOffset2 = cqo2
          Transform8x8Mode = img.[4] &&& 8u <> 0u
          ConstrainedIntra = img.[4] &&& 0x20u <> 0u
          AllowIntraInP = true }
    // the picture: started by its first slice
    let frame =
        match st.Frame with
        | :? FrameCtx as f when first > 0 -> f
        | _ ->
            let srcVa, srcSurf =
                if st.VdencMode <> 0u then addr48 st.VPipeBuf.[10] st.VPipeBuf.[11], st.VSrc
                else addr48 st.PipeBuf.[7] st.PipeBuf.[8], st.MfxSurf.[4]
            let src = readPic mem space srcVa srcSurf wPx hPx
            let refs =
                if kind = SliceI then [||]
                else
                    // MFX_AVC_REF_IDX_STATE L0 entry 0 -> frame store id ->
                    // MFX_PIPE_BUF_ADDR_STATE reference picture address
                    let e0 = int (st.RefIdx.[0].[2] &&& 0xFFu)
                    let fsid = (e0 >>> 1) &&& 0xF
                    let ra = addr48 st.PipeBuf.[19 + 2 * fsid] st.PipeBuf.[20 + 2 * fsid]
                    // (no MFX reference address: VDENC FwdRef0, DW22/23)
                    let ra = if ra <> 0UL || st.VdencMode = 0u then ra else addr48 st.VPipeBuf.[22] st.VPipeBuf.[23]
                    let p = readPic mem space ra st.MfxSurf.[0] wPx hPx
                    p.Id <- 100 + fsid
                    Trace.line ($"media: ref L0[0] entry=0x{e0:x2} fsid={fsid} va=0x{ra:x}")
                    [| p |]
            let f = FrameCtx(FrameState(wMb, hMb), src, Pic(wPx, hPx), refs)
            st.Frame <- box f
            f
    if kind = SliceP && frame.Refs.Length = 0 then Compute.Unsupported "P slice after an I slice in the same picture"
    else
    let w = st.Out
    w.Ep <- true
    w.EpSkip <- 0
    let before = int64 w.Count * 8L + int64 w.PendingBits
    let enc = Encoder(frame.Fs, frame.Src, frame.Recon, frame.Refs, cfg, frame.Slices, w)
    enc.Run()
    let sliceBits = int64 w.Count * 8L - before
    frame.Slices <- frame.Slices + 1
    frame.Bins <- frame.Bins + enc.Stats.Bins
    st.SeBits <- st.SeBits + sliceBits
    st.QpSum <- st.QpSum + qp * (endMb - first)
    let startCursor = st.Cursor
    flushOut st mem space
    let sliceBytes = st.Cursor - startCursor
    frame.SliceBytes <- frame.SliceBytes + sliceBytes
    st.SlicesDone <- st.SlicesDone + 1L
    let isLast = endMb >= wMb * hMb
    if isLast then
        // cabac_zero_words (7.4.2.10) when the slice state enables them
        if cabac && sl.[6] &&& (1u <<< 12) <> 0u then
            let rawMbBits = 3072
            let picMbs = wMb * hMb
            let need = (32 * frame.Bins - rawMbBits * picMbs + 1023) / 1024 * 3
            let k = max 0 ((need / 3 - frame.SliceBytes + 2) / 3)
            for _ in 1 .. k do
                w.Ep <- false
                w.PutByte 0uy; w.PutByte 0uy; w.PutByte 3uy
            flushOut st mem space
        deblock frame.Fs frame.Recon
        let reconVa =
            if st.PipeMode &&& (1u <<< 9) <> 0u then addr48 st.PipeBuf.[4] st.PipeBuf.[5]
            else addr48 st.PipeBuf.[1] st.PipeBuf.[2]
        writePic mem space reconVa st.MfxSurf.[0] frame.Recon
        st.Frame <- null
        st.Frames <- st.Frames + 1L
    g.Put(base' + MFC_BITSTREAM_BYTECOUNT_FRAME, uint32 st.Cursor)
    g.Put(base' + MFC_BITSTREAM_SE_BITCOUNT_FRAME, uint32 st.SeBits)
    g.Put(base' + MFC_BITSTREAM_BYTECOUNT_SLICE, uint32 sliceBytes)
    g.Put(base' + MFC_QP_STATUS_COUNT, uint32 (st.QpSum &&& 0xFFFFFF))
    g.Put(base' + MFC_AVC_NUM_SLICES, uint32 frame.Slices)
    g.Put(base' + MFC_IMAGE_STATUS_CTRL, 0u)
    g.Put(base' + MFX_ERROR_FLAG, 0u)
    g.Put(base' + MFX_MB_COUNT, uint32 endMb)
    let s = enc.Stats
    Trace.line ($"media: slice {frame.Slices - 1} type={sliceType} qp={qp} mbs {first}..{endMb - 1} cabac={cabac} dbk={cfg.DisableDbk} intra={s.IntraMbs} inter={s.InterMbs} skip={s.SkipMbs} bytes={sliceBytes} cursor={st.Cursor} last={isLast}")
    // PAK throughput: ~1 MB per 50 ns at the model clock
    Compute.Done (int64 (endMb - first) * 50L)

/// Apply one video-engine command (MFX_* / VDENC_* / VD_* / MFC_*).
let exec (g: Gpu) (st: VState) (mem: GtMem) (space: Space) (base': int) (name: string) (c: uint32[]) (len: int)
         (log: string -> unit) : Outcome =
    let std = c.[1] &&& 0xFu                                   // StandardSelect
    // Decode by opcode (dw0[31:16]): the generated command table resolves
    // 0x7000 / 0x7100 to MFX_VP8_PIC_STATE (its mask ignores the media
    // opcode), so the name alone is not reliable for MFX commands.
    let name =
        match c.[0] >>> 16 with
        | 0x7000u -> "MFX_PIPE_MODE_SELECT"
        | 0x7001u -> "MFX_SURFACE_STATE"
        | 0x7002u -> "MFX_PIPE_BUF_ADDR_STATE"
        | 0x7003u -> "MFX_IND_OBJ_BASE_ADDR_STATE"
        | 0x7048u -> "MFX_PAK_INSERT_OBJECT"
        | 0x7100u -> "MFX_AVC_IMG_STATE"
        | 0x7103u -> "MFX_AVC_SLICE_STATE"
        | 0x7104u -> "MFX_AVC_REF_IDX_STATE"
        | 0x7080u -> "VDENC_PIPE_MODE_SELECT"
        | 0x7081u -> "VDENC_SRC_SURFACE_STATE"
        | 0x7082u -> "VDENC_REF_SURFACE_STATE"
        | 0x7084u -> "VDENC_PIPE_BUF_ADDR_STATE"
        | 0x7087u -> "VDENC_WALKER_STATE"
        | 0x7085u -> "VDENC_IMG_STATE"
        | _ -> name
    match name with
    | "MFX_PIPE_MODE_SELECT" ->
        st.PipeMode <- c.[1]
        if std <> 2u || c.[1] &&& 0x10u = 0u then
            Compute.Unsupported ($"MFX_PIPE_MODE_SELECT standard {std} codec {(c.[1] >>> 4) &&& 1u} (only AVC encode is modelled)")
        else
            // a new picture: bitstream position from the buffer start
            st.Out <- BitWriter()
            st.Cursor <- 0
            st.SeBits <- 0L
            st.QpSum <- 0
            st.Frame <- null
            st.VImgQp <- -1
            Compute.Done 0L
    | "MFX_SURFACE_STATE" ->
        let id = int (c.[1] &&& 0xFu)
        st.MfxSurf.[id] <- mfxSurf c
        Compute.Done 0L
    | "MFX_PIPE_BUF_ADDR_STATE" -> st.PipeBuf <- Array.sub c 0 len; Compute.Done 0L
    | "MFX_IND_OBJ_BASE_ADDR_STATE" -> st.IndObj <- Array.sub c 0 len; Compute.Done 0L
    | "MFX_AVC_IMG_STATE" -> st.Img <- Array.sub c 0 len; Compute.Done 0L
    | "MFX_AVC_SLICE_STATE" -> st.Slice <- Array.sub c 0 len; Compute.Done 0L
    | "MFX_AVC_REF_IDX_STATE" ->
        st.RefIdx.[int (c.[1] &&& 1u)] <- Array.sub c 0 len
        Compute.Done 0L
    | "MFX_PAK_INSERT_OBJECT" -> insert st mem space c len log; Compute.Done (int64 len)
    | "VDENC_PIPE_MODE_SELECT" ->
        st.VdencMode <- 1u
        if std <> 2u then Compute.Unsupported ($"VDENC_PIPE_MODE_SELECT standard {std} (only AVC is modelled)")
        else Compute.Done 0L
    | "VDENC_SRC_SURFACE_STATE" -> st.VSrc <- vdencSurf c 2; Compute.Done 0L
    | "VDENC_REF_SURFACE_STATE" -> st.VRef <- vdencSurf c 2; Compute.Done 0L
    | "VDENC_PIPE_BUF_ADDR_STATE" -> st.VPipeBuf <- Array.sub c 0 len; Compute.Done 0L
    | "VDENC_WALKER_STATE" -> encodeSlice g st mem space base' log
    | "VDENC_IMG_STATE" ->
        if len > 14 then st.VImgQp <- int (c.[14] &&& 0xFFu)
        Compute.Done 0L
    | _ when c.[0] >>> 16 >= 0x7580u && c.[0] >>> 16 <= 0x75AFu ->
        FakeGpu.Media.Huc.exec g st.Huc mem space base' c len log
    | n when n.EndsWith "OBJECT" || n = "HUC_START" || n = "SFC_FRAME_START" -> Compute.Unsupported n
    | _ -> Compute.Done 0L                                     // other state: latched by HW, no model effect
