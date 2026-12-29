/// Gen12 (Xe-LP) sampler shared function (SFID 2) as the EUs reach it
/// through `send`: the legacy (pre-Xe2) sampler messages Mesa's brw compiler
/// emits for Gfx12.0 (sample, sample_b/l/c/d/lz/c_lz, ld, ld_lz, lod,
/// resinfo, sampleinfo, gather4(_c), ld_mcs), SIMD8 / SIMD16, 32- or 16-bit
/// payload and return formats, optional header (channel write mask,
/// texel offsets, gather component, sampler state pointer).
///
/// Message descriptor (Mesa brw_sampler_desc): [7:0] binding table index,
/// [11:8] sampler index, [16:12] message type, [18:17]+[29] SIMD mode,
/// [30] return format (16 bit).  Payload parameter order: Mesa
/// brw_sampler.c sampler_opcode_descs (Gfx9-12 layouts).
/// Filtering, wrap modes, LOD selection: SAMPLER_STATE (gen120.xml) as the
/// PRM describes them (LOD from 2x2 subspan differences, mag/min by LOD,
/// mip NONE/NEAREST/LINEAR).
module FakeGpu.RenderSampler

open System
open FakeGpu.Ppgtt
open FakeGpu.RenderSurf
open Gpu.Intel.Gen12Emu

/// State the sampler needs from the stage that sends to it.
type SamplerCtx =
    { Mem: GtMem
      Space: Space
      SurfaceStateBase: uint64
      DynamicStateBase: uint64
      BindlessSurfaceStateBase: uint64
      BindlessSamplerStateBase: uint64
      /// GPU VA of the stage's binding table.
      BindingTable: uint64
      /// Sampler state pointer (offset from DynamicStateBase) of the stage.
      SamplerStatePointer: uint32
      /// Reports a modelled-state gap the message hit (aux surface, anisotropic filter).
      Note: string -> unit
      /// AUX-TT / CCS walker of the address space (compressed textures).
      Ccs: RenderCcs.Ccs }

module Msg =
    let [<Literal>] Sample = 0
    let [<Literal>] SampleB = 1
    let [<Literal>] SampleL = 2
    let [<Literal>] SampleC = 3
    let [<Literal>] SampleD = 4
    let [<Literal>] SampleBC = 5
    let [<Literal>] SampleLC = 6
    let [<Literal>] Ld = 7
    let [<Literal>] Gather4 = 8
    let [<Literal>] Lod = 9
    let [<Literal>] Resinfo = 10
    let [<Literal>] Sampleinfo = 11
    let [<Literal>] Gather4C = 16
    let [<Literal>] Gather4Po = 17
    let [<Literal>] Gather4PoC = 18
    let [<Literal>] SampleDC = 20
    let [<Literal>] SampleLz = 24
    let [<Literal>] SampleCLz = 25
    let [<Literal>] LdLz = 26
    let [<Literal>] Ld2dmsW = 28
    let [<Literal>] LdMcs = 29
    let [<Literal>] Ld2dms = 30

/// Payload parameter names per message (Gfx12.0 layouts).
type private P =
    | U | V | R | AI | Bias | LodP | Mlod | Ref | Dudx | Dudy | Dvdx | Dvdy | Drdx | Drdy
    | Si | Mcsl | Mcsh | OffU | OffV

let private layout (mt: int) : P[] =
    match mt with
    | Msg.Sample -> [| U; V; R; AI; Mlod |]
    | Msg.SampleB -> [| Bias; U; V; R; AI; Mlod |]
    | Msg.SampleL -> [| LodP; U; V; R; AI |]
    | Msg.SampleC -> [| Ref; U; V; R; AI; Mlod |]
    | Msg.SampleD -> [| U; Dudx; Dudy; V; Dvdx; Dvdy; R; Drdx; Drdy; AI; Mlod |]
    | Msg.SampleBC -> [| Ref; Bias; U; V; R; AI |]
    | Msg.SampleLC -> [| Ref; LodP; U; V; R; AI |]
    | Msg.SampleDC -> [| Ref; U; Dudx; Dudy; V; Dvdx; Dvdy; R; Drdx; Drdy; AI |]
    | Msg.SampleLz -> [| U; V; R; AI |]
    | Msg.SampleCLz -> [| Ref; U; V; R; AI |]
    | Msg.Ld -> [| U; V; LodP; R |]
    | Msg.LdLz -> [| U; V; R |]
    | Msg.Lod -> [| U; V; R; AI |]
    | Msg.Resinfo -> [| LodP |]
    | Msg.Sampleinfo -> [||]
    | Msg.Gather4 -> [| U; V; R; AI |]
    | Msg.Gather4C -> [| Ref; U; V; R; AI |]
    | Msg.Gather4Po -> [| U; V; OffU; OffV; R |]
    | Msg.Gather4PoC -> [| Ref; U; V; OffU; OffV; R |]
    | Msg.LdMcs -> [| U; V; R; LodP |]
    | Msg.Ld2dmsW -> [| Si; Mcsl; Mcsh; U; V; R; LodP |]
    | Msg.Ld2dms -> [| Si; Mcsl; U; V; R; LodP |]
    | _ -> null

/// Decoded SAMPLER_STATE (16 bytes).
type SamplerState =
    { Disable: bool
      /// Cube Surface Control Mode = OVERRIDE (seamless cube filtering).
      CubeSeamless: bool
      MinFilter: int
      MagFilter: int
      MipFilter: int
      LodBias: float32
      MinLod: float32
      MaxLod: float32
      ShadowFunc: int
      BorderPtr: uint32
      Wrap: int[]
      NonNormalized: bool
      SrgbDecodeSkip: bool
      ReductionEnable: bool
      ReductionType: int }

let readSampler (mem: GtMem) (space: Space) (va: uint64) : SamplerState =
    let b = Array.zeroCreate 16
    mem.Read(space, va, b, 0, 16) |> ignore
    let d i = BitConverter.ToUInt32(b, 4 * i)
    let s48 (v: uint32) (bits: int) = float32 ((int (v <<< (32 - bits))) >>> (32 - bits)) / 256.0f
    { Disable = d 0 &&& 0x8000_0000u <> 0u
      CubeSeamless = d 1 &&& 1u <> 0u
      MinFilter = int ((d 0 >>> 14) &&& 7u)
      MagFilter = int ((d 0 >>> 17) &&& 7u)
      MipFilter = int ((d 0 >>> 20) &&& 3u)
      LodBias = s48 ((d 0 >>> 1) &&& 0x1FFFu) 13
      MinLod = float32 ((d 1 >>> 20) &&& 0xFFFu) / 256.0f
      MaxLod = float32 ((d 1 >>> 8) &&& 0xFFFu) / 256.0f
      ShadowFunc = int ((d 1 >>> 1) &&& 7u)
      BorderPtr = d 2 &&& ~~~0x3Fu
      Wrap = [| int ((d 3 >>> 6) &&& 7u); int ((d 3 >>> 3) &&& 7u); int (d 3 &&& 7u) |]
      NonNormalized = d 3 &&& (1u <<< 10) <> 0u
      SrgbDecodeSkip = d 2 &&& 2u <> 0u
      ReductionEnable = d 3 &&& (1u <<< 9) <> 0u
      ReductionType = int ((d 3 >>> 22) &&& 3u) }

module private Wrap =
    let [<Literal>] Wrap = 0
    let [<Literal>] Mirror = 1
    let [<Literal>] Clamp = 2
    let [<Literal>] Cube = 3
    let [<Literal>] ClampBorder = 4
    let [<Literal>] MirrorOnce = 5
    let [<Literal>] HalfBorder = 6
    let [<Literal>] MirrorBorder = 7

/// Wrap an integer texel coordinate; -1 = border.
let private wrapIdx (mode: int) (i: int) (n: int) : int =
    match mode with
    | Wrap.Wrap -> ((i % n) + n) % n
    | Wrap.Mirror ->
        let p = 2 * n
        let m = ((i % p) + p) % p
        if m < n then m else p - 1 - m
    | Wrap.Clamp | Wrap.Cube -> max 0 (min (n - 1) i)
    | Wrap.MirrorOnce ->
        let m = if i < 0 then -1 - i else i
        max 0 (min (n - 1) m)
    | _ -> if i < 0 || i >= n then -1 else i

/// PREFILTEROP shadow compare: the result is 0.0 when `texel OP ref` holds,
/// else 1.0 (Mesa programs the inverse of the API function, e.g. GL_LESS ->
/// PREFILTEROP_LEQUAL).  Ops: 0 ALWAYS 1 NEVER 2 LESS 3 EQUAL 4 LEQUAL
/// 5 GREATER 6 NOTEQUAL 7 GEQUAL.
let private shadow (func: int) (refv: float32) (t: float32) =
    let holds =
        match func with
        | 0 -> true
        | 1 -> false
        | 2 -> t < refv
        | 3 -> t = refv
        | 4 -> t <= refv
        | 5 -> t > refv
        | 6 -> t <> refv
        | _ -> t >= refv
    if holds then 0.0f else 1.0f

/// Per-message sampling worker for one lane.
type private Lane =
    { mutable U: float32; mutable V: float32; mutable R: float32; mutable AI: float32
      mutable Bias: float32; mutable Lod: float32; mutable Mlod: float32; mutable Ref: float32
      mutable Dudx: float32; mutable Dudy: float32; mutable Dvdx: float32; mutable Dvdy: float32
      mutable Drdx: float32; mutable Drdy: float32
      mutable UI: int; mutable VI: int; mutable RI: int; mutable LodI: int; mutable SiI: int
      mutable OffU: int; mutable OffV: int }

let private newLane () =
    { U = 0.0f; V = 0.0f; R = 0.0f; AI = 0.0f; Bias = 0.0f; Lod = 0.0f; Mlod = 0.0f; Ref = 0.0f
      Dudx = 0.0f; Dudy = 0.0f; Dvdx = 0.0f; Dvdy = 0.0f; Drdx = 0.0f; Drdy = 0.0f
      UI = 0; VI = 0; RI = 0; LodI = 0; SiI = 0; OffU = 0; OffV = 0 }

/// Fetch one element of `s` (texel coordinates already wrapped) as RGBA
/// channel values, with channel select / sRGB applied by the caller.
let private fetch (tm: TexMem) (s: Surf) (x: int) (y: int) (slice: int) (lod: int) (out: uint32[]) =
    let f = s.Fmt
    if isNull f then
        out.[0] <- 0u; out.[1] <- 0u; out.[2] <- 0u; out.[3] <- 0u
    elif f.Compressed then
        // block-compressed: fetch the block holding the texel and decode it
        let va = elementVa s (x / f.Bw) (y / f.Bh) slice lod
        let b = tm.ReadElem(va, f.Cpp)
        if not (RenderTexc.decodeTexel f.Name b (x % f.Bw) (y % f.Bh) out) then
            out.[0] <- 0u; out.[1] <- 0u; out.[2] <- 0u; out.[3] <- 0u
    else
        let va =
            if s.Type = SurfType.Buffer then s.Base + uint64 (int64 x * int64 f.Cpp)
            else elementVa s x y slice lod
        let b = tm.ReadElem(va, max 1 f.Cpp)
        decode f b 0 out

let private applyScs (s: Surf) (isInt: bool) (v: uint32[]) (out: uint32[]) =
    let one = if isInt then 1u else f2u 1.0f
    for c in 0 .. 3 do
        out.[c] <-
            match s.Scs.[c] with
            | 0 -> 0u
            | 1 -> one
            | 4 -> v.[0]
            | 5 -> v.[1]
            | 6 -> v.[2]
            | 7 -> v.[3]
            | _ -> v.[c]

/// Cube map: major axis selection -> (face, s, t) with s,t in [0,1].
let private cubeFace (x: float32) (y: float32) (z: float32) =
    let ax, ay, az = abs x, abs y, abs z
    let face, sc, tc, ma =
        if ax >= ay && ax >= az then (if x >= 0.0f then 0, -z, -y, ax else 1, z, -y, ax)
        elif ay >= az then (if y >= 0.0f then 2, x, z, ay else 3, x, -z, ay)
        else (if z >= 0.0f then 4, x, -y, az else 5, -x, -y, az)
    let ma = if ma = 0.0f then 1.0f else ma
    face, (sc / ma + 1.0f) * 0.5f, (tc / ma + 1.0f) * 0.5f

/// Execute one sampler message; returns the response (Rlen GRFs).
let send (ctx: SamplerCtx) (req: EuSharedSend) : byte[] =
    let desc = req.Desc
    let bti = desc &&& 0xFFu
    let samplerIdx = int ((desc >>> 8) &&& 0xFu)
    let mt = int ((desc >>> 12) &&& 0x1Fu)
    let simdMode = int ((desc >>> 17) &&& 3u) ||| (int ((desc >>> 29) &&& 1u) <<< 2)
    let ret16 = (desc >>> 30) &&& 1u <> 0u
    let lanes, half =
        match simdMode with
        | 1 -> 8, false
        | 2 -> 16, false
        | 5 -> 8, true
        | 6 -> 16, true
        | 0 -> raise (EuSharedUnsupported "sampler SIMD4x2 / SIMD8D message")
        | _ -> raise (EuSharedUnsupported ($"sampler SIMD mode {simdMode}"))
    let lay = layout mt
    if isNull lay then raise (EuSharedUnsupported ($"sampler message type {mt}"))
    let p = req.Payload
    let hdrRegs = if req.Header then 1 else 0
    let hdr i = if req.Header then BitConverter.ToUInt32(p, 4 * i) else 0u
    let h2 = hdr 2
    let chanDisable = if req.Header then int ((h2 >>> 12) &&& 0xFu) else 0
    let sx4 (v: uint32) = (int (v <<< 28)) >>> 28
    let offU, offV, offR = sx4 ((h2 >>> 8) &&& 0xFu), sx4 ((h2 >>> 4) &&& 0xFu), sx4 (h2 &&& 0xFu)
    let gatherComp = int ((h2 >>> 16) &&& 3u)
    // parameters
    let regsPerParam = if half then 1 else max 1 (lanes / 8)
    let payloadRegs = p.Length / 32
    let nParams = min lay.Length ((payloadRegs - hdrRegs) / regsPerParam)
    let ls = Array.init lanes (fun _ -> newLane ())
    let isFetch = mt = Msg.Ld || mt = Msg.LdLz || mt = Msg.LdMcs || mt = Msg.Ld2dms || mt = Msg.Ld2dmsW || mt = Msg.Resinfo
    for k in 0 .. nParams - 1 do
        let baseReg = hdrRegs + k * regsPerParam
        for l in 0 .. lanes - 1 do
            let raw =
                if half then uint32 (BitConverter.ToUInt16(p, baseReg * 32 + 2 * l))
                else BitConverter.ToUInt32(p, baseReg * 32 + 4 * l)
            let fv = if half then halfToFloat raw else u2f raw
            let iv = if half then int (int16 (uint16 raw)) else int raw
            let x = ls.[l]
            match lay.[k] with
            | U -> x.U <- fv; x.UI <- iv
            | V -> x.V <- fv; x.VI <- iv
            | R -> x.R <- fv; x.RI <- iv
            | AI -> x.AI <- fv
            | Bias -> x.Bias <- fv
            | LodP -> x.Lod <- fv; x.LodI <- iv
            | Mlod -> x.Mlod <- fv
            | Ref -> x.Ref <- fv
            | Dudx -> x.Dudx <- fv
            | Dudy -> x.Dudy <- fv
            | Dvdx -> x.Dvdx <- fv
            | Dvdy -> x.Dvdy <- fv
            | Drdx -> x.Drdx <- fv
            | Drdy -> x.Drdy <- fv
            | Si -> x.SiI <- iv
            | Mcsl | Mcsh -> ()
            | OffU -> x.OffU <- iv
            | OffV -> x.OffV <- iv
    // surface
    let tm = TexMem(ctx.Mem, ctx.Space)
    let surf =
        if bti = 252u then readSurfaceState ctx.Mem ctx.Space (ctx.BindlessSurfaceStateBase + (uint64 (req.ExDesc >>> 12) <<< 6))
        else
            let e = ctx.Mem.Read32(ctx.Space, ctx.BindingTable + 4UL * uint64 bti)
            readSurfaceState ctx.Mem ctx.Space (ctx.SurfaceStateBase + uint64 (e &&& ~~~0x3Fu))
    let samp =
        let ptr =
            if req.Header && hdr 3 &&& ~~~0x1Fu <> 0u then uint64 (hdr 3 &&& ~~~0x1Fu)
            else uint64 ctx.SamplerStatePointer
        readSampler ctx.Mem ctx.Space (ctx.DynamicStateBase + ptr + 16UL * uint64 samplerIdx)
    if surf.AuxMode <> 0 && not (RenderCcs.usesCcs surf.AuxMode) then ctx.Note ("tex_aux" + string surf.AuxMode)
    // CCS: a block in the CLEAR state reads as the surface's clear colour
    let ccsOn = RenderCcs.usesCcs surf.AuxMode && ctx.Ccs.Enabled && surf.Type <> SurfType.Buffer
    if RenderCcs.usesCcs surf.AuxMode && not ctx.Ccs.Enabled then ctx.Note "tex_ccs_without_aux_table"
    let clearTexel =
        lazy (
            let o = Array.zeroCreate<uint32> 4
            if not (isNull surf.Fmt) then decode surf.Fmt (RenderCcs.clearBytes ctx.Ccs ctx.Mem ctx.Space surf) 0 o
            o)
    if not (isNull surf.Fmt) && surf.Fmt.Compressed && not (RenderTexc.supported surf.Fmt.Name) then
        ctx.Note ("tex_format_" + surf.Fmt.Name)
    if isNull surf.Fmt && surf.Type <> SurfType.Null then ctx.Note ($"tex_format_0x{surf.FormatId:x}")
    let fetch (tm: TexMem) (s: Surf) (x: int) (y: int) (slice: int) (lod: int) (out: uint32[]) =
        if ccsOn && not (isNull s.Fmt) && not s.Fmt.Compressed
           && ctx.Ccs.State(ctx.Ccs.Entry(s, x, y, slice, lod, elementVa s x y slice lod)) = RenderCcs.Clear then
            Array.blit clearTexel.Value 0 out 0 4
        else fetch tm s x y slice lod out
    if samp.MinFilter = 2 || samp.MagFilter = 2 then ctx.Note "sampler_aniso"
    let fmt = surf.Fmt
    let isInt = not (isNull fmt) && fmt.IsInt
    let srgb = not (isNull fmt) && fmt.Srgb && not samp.SrgbDecodeSkip
    let border =
        let b = Array.zeroCreate 16
        ctx.Mem.Read(ctx.Space, ctx.DynamicStateBase + uint64 samp.BorderPtr, b, 0, 16) |> ignore
        Array.init 4 (fun i -> BitConverter.ToUInt32(b, 4 * i))
    let results = Array.init lanes (fun _ -> Array.zeroCreate<uint32> 4)
    let tmp = Array.zeroCreate<uint32> 4
    let tmp2 = Array.zeroCreate<uint32> 4
    let laneOn l = (req.ExecMask >>> l) &&& 1u <> 0u
    let baseLevel = surf.MinLod
    let maxLevel = baseLevel + surf.MipCount
    let is3D = surf.Type = SurfType.S3D
    let isCube = surf.Type = SurfType.Cube
    let is1D = surf.Type = SurfType.S1D
    // fetch a texel with wrap / border handling for level lv
    let seamless = surf.Type = SurfType.Cube && samp.CubeSeamless
    let texel (x: int) (y: int) (z: int) (slice: int) (lv: int) (out: uint32[]) =
        let w, h, d = lodSize surf lv
        // seamless cube: a texel off the face edge is the neighbouring face's
        // texel in that direction (the texel centre's direction re-projected)
        let x, y, slice =
            if seamless && (x < 0 || y < 0 || x >= w || y >= h) then
                let sc = 2.0f * (float32 x + 0.5f) / float32 w - 1.0f
                let tc = 2.0f * (float32 y + 0.5f) / float32 h - 1.0f
                let face = slice % 6
                let dx, dy, dz =
                    match face with
                    | 0 -> 1.0f, -tc, -sc
                    | 1 -> -1.0f, -tc, sc
                    | 2 -> sc, 1.0f, tc
                    | 3 -> sc, -1.0f, -tc
                    | 4 -> sc, -tc, 1.0f
                    | _ -> -sc, -tc, -1.0f
                let f2, s2, t2 = cubeFace dx dy dz
                max 0 (min (w - 1) (int (floor (s2 * float32 w)))), max 0 (min (h - 1) (int (floor (t2 * float32 h)))), slice - face + f2
            else x, y, slice
        let xi = wrapIdx samp.Wrap.[0] x w
        let yi = if is1D then 0 else wrapIdx samp.Wrap.[1] y h
        let zi = if is3D then wrapIdx samp.Wrap.[2] z d else 0
        if xi < 0 || yi < 0 || zi < 0 then
            for c in 0 .. 3 do out.[c] <- border.[c]
        else
            fetch tm surf xi yi (if is3D then zi else slice) lv tmp
            let mutable t = tmp
            if srgb then
                for c in 0 .. 2 do tmp.[c] <- f2u (srgbToLinear (u2f tmp.[c]))
            applyScs surf isInt t out
    let sampleLevel (u: float32) (v: float32) (r: float32) (slice: int) (lv: int) (linear: bool) (out: uint32[]) =
        let w, h, d = lodSize surf lv
        let fu = if samp.NonNormalized then u else u * float32 w
        let fv = if samp.NonNormalized then v else v * float32 h
        let fr = if samp.NonNormalized then r else r * float32 d
        if not linear || isInt then
            let x = int (floor fu) + offU
            let y = int (floor fv) + offV
            let z = int (floor fr) + offR
            texel x y z slice lv out
        else
            let xf = fu - 0.5f
            let yf = fv - 0.5f
            let x0 = int (floor xf)
            let y0 = int (floor yf)
            // 8-bit sub-texel weights, as the hardware filter
            let ax = float32 (Math.Round(float (xf - floor xf) * 256.0)) / 256.0f
            let ay = float32 (Math.Round(float (yf - floor yf) * 256.0)) / 256.0f
            let acc = Array.zeroCreate<float32> 4
            let add (x: int) (y: int) (wgt: float32) =
                if wgt <> 0.0f then
                    texel (x + offU) (y + offV) (int (floor fr) + offR) slice lv tmp2
                    for c in 0 .. 3 do acc.[c] <- acc.[c] + wgt * u2f tmp2.[c]
            if is1D then
                add x0 0 (1.0f - ax)
                add (x0 + 1) 0 ax
            else
                add x0 y0 ((1.0f - ax) * (1.0f - ay))
                add (x0 + 1) y0 (ax * (1.0f - ay))
                add x0 (y0 + 1) ((1.0f - ax) * ay)
                add (x0 + 1) (y0 + 1) (ax * ay)
            for c in 0 .. 3 do out.[c] <- f2u acc.[c]
    let resp = Array.zeroCreate<byte> (req.Rlen * 32)
    let enabled = [| for c in 0 .. 3 do if (chanDisable >>> c) &&& 1 = 0 then yield c |]
    let regsPerChan = if ret16 then 1 else max 1 (lanes / 8)
    let writeResult (l: int) (vals: uint32[]) =
        enabled |> Array.iteri (fun k c ->
            let reg = k * regsPerChan
            if ret16 then
                let hv =
                    if isInt then uint16 vals.[c] else uint16 (floatToHalf (u2f vals.[c]))
                let off = reg * 32 + 2 * l
                if off + 2 <= resp.Length then BitConverter.TryWriteBytes(Span<byte>(resp, off, 2), hv) |> ignore
            else
                let off = reg * 32 + 4 * l
                if off + 4 <= resp.Length then BitConverter.TryWriteBytes(Span<byte>(resp, off, 4), vals.[c]) |> ignore)
    match mt with
    | Msg.Resinfo ->
        for l in 0 .. lanes - 1 do
            if laneOn l then
                let lv = baseLevel + ls.[l].LodI
                let w, h, d = lodSize surf lv
                let r = results.[l]
                if surf.Type = SurfType.Buffer then
                    r.[0] <- uint32 surf.Width; r.[1] <- 0u; r.[2] <- 0u
                else
                    r.[0] <- uint32 w
                    r.[1] <- (if is1D then uint32 surf.Depth else uint32 h)
                    r.[2] <- (if is3D then uint32 d elif is1D then 0u else uint32 surf.Depth)
                r.[3] <- uint32 (surf.MipCount + 1)
                if ls.[l].LodI > surf.MipCount then r.[0] <- 0u; r.[1] <- 0u; r.[2] <- 0u
                writeResult l r
    | Msg.Sampleinfo ->
        for l in 0 .. lanes - 1 do
            if laneOn l then
                let r = results.[l]
                r.[0] <- uint32 surf.NumSamples; r.[1] <- 0u; r.[2] <- 0u; r.[3] <- 0u
                writeResult l r
    | Msg.LdMcs ->
        // no MCS surface modelled: every sample maps to itself (MCS = 0)
        for l in 0 .. lanes - 1 do
            if laneOn l then writeResult l results.[l]
    | _ ->
        // LOD per lane (implicit derivatives from 2x2 subspans)
        let lodOf (l: int) =
            let x = ls.[l]
            let w0, h0, d0 = lodSize surf baseLevel
            let rho (dudx: float32) (dvdx: float32) (dudy: float32) (dvdy: float32) =
                let sw = if samp.NonNormalized then 1.0f else float32 w0
                let sh = if samp.NonNormalized then 1.0f else float32 h0
                let px = sqrt ((dudx * sw) * (dudx * sw) + (dvdx * sh) * (dvdx * sh))
                let py = sqrt ((dudy * sw) * (dudy * sw) + (dvdy * sh) * (dvdy * sh))
                max px py
            let lambda =
                match mt with
                | Msg.SampleL | Msg.SampleLC -> x.Lod
                | Msg.SampleLz | Msg.SampleCLz | Msg.Gather4 | Msg.Gather4C | Msg.Gather4Po | Msg.Gather4PoC -> 0.0f
                | Msg.SampleD | Msg.SampleDC ->
                    let r = rho x.Dudx x.Dvdx x.Dudy x.Dvdy
                    if r = 0.0f then Single.NegativeInfinity else float32 (Math.Log2(float r))
                | _ ->
                    let q = l &&& ~~~3
                    let a = ls.[q]
                    let bx = ls.[q + 1]
                    let cy = ls.[q + 2]
                    let r = rho (bx.U - a.U) (bx.V - a.V) (cy.U - a.U) (cy.V - a.V)
                    let r = if is1D then abs ((bx.U - a.U) * (if samp.NonNormalized then 1.0f else float32 w0)) else r
                    if r = 0.0f then Single.NegativeInfinity else float32 (Math.Log2(float r))
            let lambda =
                match mt with
                | Msg.SampleB | Msg.SampleBC -> lambda + x.Bias + samp.LodBias
                | Msg.SampleL | Msg.SampleLC | Msg.SampleLz | Msg.SampleCLz -> lambda
                | _ -> lambda + samp.LodBias
            let lambda = if Single.IsNaN lambda then 0.0f else lambda
            let lo = max samp.MinLod x.Mlod
            let lambda = max lo (min samp.MaxLod lambda)
            lambda
        if mt = Msg.Lod then
            for l in 0 .. lanes - 1 do
                if laneOn l then
                    let lam = lodOf l
                    let r = results.[l]
                    r.[0] <- f2u (min lam (float32 surf.MipCount)); r.[1] <- f2u lam; r.[2] <- 0u; r.[3] <- 0u
                    writeResult l r
        else
        for l in 0 .. lanes - 1 do
            if laneOn l then
                let x = ls.[l]
                let r = results.[l]
                if isFetch then
                    let lv = baseLevel + (if mt = Msg.Ld then x.LodI else 0)
                    let w, h, d = lodSize surf lv
                    let xi = x.UI + offU
                    let yi = x.VI + offV
                    let zi = x.RI + offR
                    let slice = if is1D then x.VI else zi
                    let oob =
                        lv > maxLevel || xi < 0 || xi >= (if surf.Type = SurfType.Buffer then surf.Width else w)
                        || (not is1D && surf.Type <> SurfType.Buffer && (yi < 0 || yi >= h))
                        || (is3D && (zi < 0 || zi >= d))
                        || (not is3D && surf.Type <> SurfType.Buffer && (slice < 0 || slice >= surf.Depth))
                    if oob then
                        for c in 0 .. 3 do r.[c] <- 0u
                    else
                        fetch tm surf xi (if is1D then 0 else yi) (if is3D then zi elif surf.Type = SurfType.Buffer then 0 else slice) lv tmp
                        if srgb then
                            for c in 0 .. 2 do tmp.[c] <- f2u (srgbToLinear (u2f tmp.[c]))
                        applyScs surf isInt tmp r
                else
                    let mutable u, v, rr = x.U, x.V, x.R
                    let mutable slice = 0
                    if isCube then
                        let face, s, t = cubeFace x.U x.V x.R
                        u <- s; v <- t
                        slice <- face + 6 * int (Math.Round(float x.AI))
                    elif is1D then
                        slice <- int (Math.Round(float x.V))
                        v <- 0.0f
                    elif not is3D then
                        slice <- int (Math.Round(float x.R))
                        if not surf.IsArray then slice <- 0
                    // a cube surface's Depth counts cubes (6 faces each), not faces
                    let slice = max 0 (min ((if isCube then 6 * surf.Depth else surf.Depth) - 1) slice)
                    let lam = lodOf l
                    let gather = mt = Msg.Gather4 || mt = Msg.Gather4C || mt = Msg.Gather4Po || mt = Msg.Gather4PoC
                    if gather then
                        // the 2x2 footprint of a bilinear fetch, component gatherComp
                        let lv = baseLevel
                        let w, h, _ = lodSize surf lv
                        let fu = (if samp.NonNormalized then u else u * float32 w) - 0.5f + float32 x.OffU
                        let fv = (if samp.NonNormalized then v else v * float32 h) - 0.5f + float32 x.OffV
                        let x0 = int (floor fu)
                        let y0 = int (floor fv)
                        // order: (0,1), (1,1), (1,0), (0,0)
                        let pts = [| x0, y0 + 1; x0 + 1, y0 + 1; x0 + 1, y0; x0, y0 |]
                        for k in 0 .. 3 do
                            let px, py = pts.[k]
                            texel (px + offU) (py + offV) 0 slice lv tmp2
                            r.[k] <-
                                if mt = Msg.Gather4C || mt = Msg.Gather4PoC then f2u (shadow samp.ShadowFunc x.Ref (u2f tmp2.[0]))
                                else tmp2.[gatherComp]
                    else
                    let mag = lam <= 0.0f
                    let linear = (if mag then samp.MagFilter else samp.MinFilter) <> 0
                    let lv0, lv1, frac =
                        match samp.MipFilter with
                        | 0 -> baseLevel, baseLevel, 0.0f
                        | 1 ->
                            let lv = baseLevel + int (floor (float (max 0.0f lam) + 0.5))
                            let lv = if mag then baseLevel else lv
                            min maxLevel lv, min maxLevel lv, 0.0f
                        | _ ->
                            if mag then baseLevel, baseLevel, 0.0f
                            else
                                let fl = floor lam
                                let a = min maxLevel (baseLevel + int fl)
                                let b = min maxLevel (a + 1)
                                a, b, lam - fl
                    sampleLevel u v rr slice lv0 linear r
                    if lv1 <> lv0 && frac > 0.0f then
                        let r2 = Array.zeroCreate<uint32> 4
                        sampleLevel u v rr slice lv1 linear r2
                        for c in 0 .. 3 do r.[c] <- f2u ((1.0f - frac) * u2f r.[c] + frac * u2f r2.[c])
                    if mt = Msg.SampleC || mt = Msg.SampleBC || mt = Msg.SampleLC || mt = Msg.SampleCLz || mt = Msg.SampleDC then
                        let res = shadow samp.ShadowFunc x.Ref (u2f r.[0])
                        r.[0] <- f2u res; r.[1] <- f2u res; r.[2] <- f2u res; r.[3] <- f2u 1.0f
                writeResult l r
    resp
