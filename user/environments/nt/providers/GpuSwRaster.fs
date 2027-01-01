/// 100% Pure-F# `rbt-gpu` Common IR (`Gpu.Ir.Kernel`) Software Rasterizer &
/// `Render/1` Command Stream Recorder, operating DIRECTLY on off-heap
/// `EnvironmentBuffers` (`EnvBuf.BufRef`) memory (zero GC-heap framebuffers/textures!).
///
/// Faithfully implements `rbt-gpu/src/Software/` (Shader compiler, SSA/local
/// interpreter, 6-plane homogeneous clipper, D3D11 viewport/scissor, top-left
/// rasterizer, perspective-correct varyings, point/bilinear texture sampler,
/// depth test/write, full D3D11 blend equations) while compiling cleanly under
/// BOTH pinned `rbtc --shared --target x86_64-windows` AND hosted .NET / FSI.
module Rbt.Nt.GpuSwRaster

open System
open Gpu.Ir
open Rbt.Nt.D3dNativeMem
#if RBT_NT
open Rbt.Stdlib
#endif

// ---- Portable Math Wrappers (rbtc Rbt.Stdlib.Math + hosted .NET) ------------

let inline private mSqrt (x: float) : float =
#if RBT_NT
    Rbt.Stdlib.Math.sqrt x
#else
    Math.Sqrt x
#endif

let inline private mFloor (x: float) : float =
#if RBT_NT
    Rbt.Stdlib.Math.floor x
#else
    Math.Floor x
#endif

let inline private mCeil (x: float) : float =
#if RBT_NT
    Rbt.Stdlib.Math.ceil x
#else
    Math.Ceiling x
#endif

let inline private mRound (x: float) : float =
#if RBT_NT
    Rbt.Stdlib.Math.round x
#else
    Math.Round x
#endif

let inline private mTrunc (x: float) : float =
    if x >= 0.0 then mFloor x else mCeil x

let inline private mSin (x: float) : float =
#if RBT_NT
    Rbt.Stdlib.Math.sin x
#else
    Math.Sin x
#endif

let inline private mCos (x: float) : float =
#if RBT_NT
    Rbt.Stdlib.Math.cos x
#else
    Math.Cos x
#endif

let inline private mTan (x: float) : float =
#if RBT_NT
    Rbt.Stdlib.Math.tan x
#else
    Math.Tan x
#endif

let inline private mAsin (x: float) : float =
#if RBT_NT
    Rbt.Stdlib.Math.asin x
#else
    Math.Asin x
#endif

let inline private mAcos (x: float) : float =
#if RBT_NT
    Rbt.Stdlib.Math.acos x
#else
    Math.Acos x
#endif

let inline private mAtan (x: float) : float =
#if RBT_NT
    Rbt.Stdlib.Math.atan x
#else
    Math.Atan x
#endif

let inline private mAtan2 (y: float) (x: float) : float =
#if RBT_NT
    Rbt.Stdlib.Math.atan2 y x
#else
    Math.Atan2(y, x)
#endif

let inline private mPow (x: float) (y: float) : float =
#if RBT_NT
    Rbt.Stdlib.Math.pow x y
#else
    Math.Pow(x, y)
#endif

let inline private mLog2 (x: float) : float =
#if RBT_NT
    Rbt.Stdlib.Math.log2 x
#else
    Math.Log(x) / Math.Log(2.0)
#endif

let inline private clamp01 (x: float) : float =
    if x <> x then 0.0
    elif x < 0.0 then 0.0
    elif x > 1.0 then 1.0
    else x

let inline private isFinite (x: float) : bool =
    let b = BitConverter.DoubleToInt64Bits x
    (b &&& 0x7FF0000000000000L) < 0x7FF0000000000000L

// ---- 4-Component Raw 32-bit Register Value (matches rbt-gpu Software) -------

[<Struct>]
type Vec4U = {
    X: uint32
    Y: uint32
    Z: uint32
    W: uint32
}

let inline vZero () : Vec4U = { X = 0u; Y = 0u; Z = 0u; W = 0u }
let inline vScalarU (x: uint32) : Vec4U = { X = x; Y = 0u; Z = 0u; W = 0u }
let inline vScalarF (x: float) : Vec4U = { X = floatToU32Bits x; Y = 0u; Z = 0u; W = 0u }
let inline vBool (b: bool) : Vec4U = { X = (if b then 1u else 0u); Y = 0u; Z = 0u; W = 0u }

let inline vFloat4 (x: float) (y: float) (z: float) (w: float) : Vec4U =
    { X = floatToU32Bits x; Y = floatToU32Bits y; Z = floatToU32Bits z; W = floatToU32Bits w }

let inline vGet (v: Vec4U) (i: int) : uint32 =
    match i with
    | 0 -> v.X
    | 1 -> v.Y
    | 2 -> v.Z
    | _ -> v.W

let inline vSet (v: Vec4U) (i: int) (u: uint32) : Vec4U =
    match i with
    | 0 -> { v with X = u }
    | 1 -> { v with Y = u }
    | 2 -> { v with Z = u }
    | _ -> { v with W = u }

let inline vGetF (v: Vec4U) (i: int) : float = u32BitsToFloat (vGet v i)

let inline tyWidth (t: Ty) : int =
    match t with
    | Scalar _ -> 1
    | Vec (_, n) -> n
    | Ptr _ -> 1

let inline tyKind (t: Ty) : ScalarTy =
    match t with
    | Scalar s | Vec (s, _) -> s
    | Ptr _ -> U32

// ---- Render/1 Command Stream Log (VirGL / Gpu3D/1 ready) --------------------

type RenderCmd =
    | RCmdCreateBuffer of id: int * byteWidth: int * bindFlags: int
    | RCmdCreateTexture of id: int * width: int * height: int * format: int
    | RCmdCreateShader of id: int * kernel: Kernel
    | RCmdClearRtv of texId: int * r: float * g: float * b: float * a: float
    | RCmdClearDsv of texId: int * flags: int * depth: float * stencil: int
    | RCmdDraw of vsId: int * psId: int * vertexCount: int * instanceCount: int * startVertex: int * startInstance: int
    | RCmdDrawIndexed of vsId: int * psId: int * indexCount: int * instanceCount: int * startIndex: int * baseVertex: int * startInstance: int
    | RCmdCopyResource of dstId: int * srcId: int
    | RCmdPresent of swapChainId: int * width: int * height: int * frameIndex: int

// ---- Compiled IR Shader -----------------------------------------------------

type CompiledShader = {
    Kernel: Kernel
    Code: Instr[]
    Jump: int[]
    Types: Ty[]
    Constants: Vec4U[]
    InputCount: int
    OutputCount: int
    UsesQuad: bool
}

let private evalConst (t: Ty) (c: Const) : Vec4U =
    let one = function
        | CF32 f -> floatToU32Bits (float f)
        | CI32 i -> uint32 i
        | CU32 u -> u
        | CBool b -> if b then 1u else 0u
        | CVec _ -> 0u
    match c with
    | CVec xs ->
        let mutable v = vZero ()
        let mutable i = 0
        let mutable cur = xs
        while not (List.isEmpty cur) && i < 4 do
            v <- vSet v i (one (List.head cur))
            cur <- List.tail cur
            i <- i + 1
        v
    | _ -> vScalarU (one c)

/// Flatten a validated `Gpu.Ir.Kernel` into flat `Instr[]` + `Jump[]` for fast execution.
let compileKernel (k: Kernel) : Result<CompiledShader, string> =
    match Validate.kernel k with
    | Error e -> Error e
    | Ok () ->
        let code = ResizeArray<Instr>()
        let jump = ResizeArray<int>()
        let types = Array.create (max 1 k.NextId) (Scalar Bool)
        let constants = Array.create (max 1 k.NextId) (vZero ())
        let mutable usesQuad = false

        let mutable maxIn = 0
        for inp in k.Inputs do
            if inp.Index + 1 > maxIn then maxIn <- inp.Index + 1
        let mutable maxOut = 0
        for outp in k.Outputs do
            if outp.Index + 1 > maxOut then maxOut <- outp.Index + 1

        let emit (ins: Instr) (dst: int) =
            code.Add ins
            jump.Add dst

        let rec flatten (loopStart: int) (breaks: ResizeArray<int>) (blk: Block) =
            let mutable cur = blk.Instrs
            while not (List.isEmpty cur) do
                let ins = List.head cur
                cur <- List.tail cur
                let pc = code.Count
                emit ins (pc + 1)
                match ins with
                | Instr.If (_, thenBlk, elseBlk) ->
                    flatten loopStart breaks thenBlk
                    let skipPc = code.Count
                    emit Instr.Continue 0
                    jump.[pc] <- code.Count
                    flatten loopStart breaks elseBlk
                    jump.[skipPc] <- code.Count
                | Instr.Loop bodyBlk ->
                    let exits = ResizeArray<int>()
                    flatten pc exits bodyBlk
                    emit Instr.Continue pc
                    for p in 0 .. exits.Count - 1 do
                        jump.[exits.[p]] <- code.Count
                | Instr.Break -> breaks.Add pc
                | Instr.Continue -> jump.[pc] <- loopStart
                | Instr.Const (v, t, c) ->
                    types.[v] <- t
                    constants.[v] <- evalConst t c
                | Instr.Bin (v, t, _, _, _)
                | Instr.Un (v, t, _, _)
                | Instr.Extract (v, t, _, _)
                | Instr.Insert (v, t, _, _, _)
                | Instr.Compose (v, t, _)
                | Instr.Select (v, t, _, _, _)
                | Instr.AllocLocal (v, t)
                | Instr.LoadLocal (v, t, _)
                | Instr.LoadInput (v, t, _)
                | Instr.LoadBuiltin (v, t, _)
                | Instr.LoadUniform (v, t, _, _)
                | Instr.LoadUniformOffset (v, t, _, _, _)
                | Instr.LoadBuffer (v, t, _, _)
                | Instr.LoadShared (v, t, _)
                | Instr.AtomicBuffer (v, t, _, _, _, _)
                | Instr.AtomicShared (v, t, _, _, _)
                | Instr.LoadImage (v, t, _, _)
                | Instr.TexelFetch (v, t, _, _, _)
                | Instr.TextureSize (v, t, _, _)
                | Instr.SampleTexture (v, t, _, _)
                | Instr.SampleTextureLod (v, t, _, _, _)
                | Instr.SampleTextureWithSampler (v, t, _, _, _)
                | Instr.SampleTextureLodWithSampler (v, t, _, _, _, _)
                | Instr.SampleCubeWithSampler (v, t, _, _, _)
                | Instr.MatrixTimesVector (v, t, _, _) ->
                    types.[v] <- t
                | Instr.Dfdx (v, t, _)
                | Instr.Dfdy (v, t, _) ->
                    types.[v] <- t
                    usesQuad <- true
                | _ -> ()

        flatten 0 (ResizeArray<int>()) k.Body
        Ok {
            Kernel = k
            Code = code.ToArray()
            Jump = jump.ToArray()
            Types = types
            Constants = constants
            InputCount = maxIn
            OutputCount = maxOut
            UsesQuad = usesQuad
        }

// ---- Off-Heap Resource Views (direct EnvBuf addresses!) ---------------------

type OffHeapBuf = {
    Addr: int64
    Size: int
}

type OffHeapTex = {
    Addr: int64
    Width: int
    Height: int
    RowPitch: int
    Format: int
}

type SamplerCfg = {
    LinearFilter: bool
    AddressU: int // 1=WRAP, 2=MIRROR, 3=CLAMP, 4=BORDER
    AddressV: int
    BorderR: float
    BorderG: float
    BorderB: float
    BorderA: float
    MipLodBias: float
}

let defaultSampler : SamplerCfg = {
    LinearFilter = false
    AddressU = 3
    AddressV = 3
    BorderR = 0.0
    BorderG = 0.0
    BorderB = 0.0
    BorderA = 0.0
    MipLodBias = 0.0
}

type StageBindings = {
    ConstantBufs: OffHeapBuf option[] // 0..13
    Textures: OffHeapTex option[]     // 0..15 (SRV slots t0..t15)
    Samplers: SamplerCfg option[]     // 0..15 (sampler slots s0..s15)
}

let emptyStageBindings () : StageBindings = {
    ConstantBufs = Array.create 14 None
    Textures = Array.create 16 None
    Samplers = Array.create 16 None
}

// ---- Off-Heap Pixel Read / Write (RGBA8, BGRA8, SRGB, F32, Depth) -----------

let private srgbDecode (x: float) : float =
    if x <= 0.04045 then x / 12.92 else mPow ((x + 0.055) / 1.055) 2.4

let private srgbEncode (x: float) : float =
    if x <= 0.0031308 then x * 12.92 else 1.055 * mPow x (1.0 / 2.4) - 0.055

let inline private quantizeByte (v: float) : int =
    int (mRound (clamp01 v * 255.0))

let readTexel (t: OffHeapTex) (x: int) (y: int) : float * float * float * float =
    if t.Addr = 0L || x < 0 || y < 0 || x >= t.Width || y >= t.Height then
        (0.0, 0.0, 0.0, 1.0)
    else
        let rowAddr = t.Addr + int64 y * int64 t.RowPitch
        match t.Format with
        | DXGI_FORMAT_R8G8B8A8_UNORM ->
            let p = rowAddr + int64 x * 4L
            (float (readU8 p) / 255.0, float (readU8 (p + 1L)) / 255.0, float (readU8 (p + 2L)) / 255.0, float (readU8 (p + 3L)) / 255.0)
        | DXGI_FORMAT_R8G8B8A8_UNORM_SRGB ->
            let p = rowAddr + int64 x * 4L
            (srgbDecode (float (readU8 p) / 255.0), srgbDecode (float (readU8 (p + 1L)) / 255.0),
             srgbDecode (float (readU8 (p + 2L)) / 255.0), float (readU8 (p + 3L)) / 255.0)
        | DXGI_FORMAT_B8G8R8A8_UNORM | DXGI_FORMAT_B8G8R8X8_UNORM ->
            let p = rowAddr + int64 x * 4L
            let a = if t.Format = DXGI_FORMAT_B8G8R8X8_UNORM then 1.0 else float (readU8 (p + 3L)) / 255.0
            (float (readU8 (p + 2L)) / 255.0, float (readU8 (p + 1L)) / 255.0, float (readU8 p) / 255.0, a)
        | DXGI_FORMAT_B8G8R8A8_UNORM_SRGB ->
            let p = rowAddr + int64 x * 4L
            (srgbDecode (float (readU8 (p + 2L)) / 255.0), srgbDecode (float (readU8 (p + 1L)) / 255.0),
             srgbDecode (float (readU8 p) / 255.0), float (readU8 (p + 3L)) / 255.0)
        | DXGI_FORMAT_R32G32B32A32_FLOAT ->
            let p = rowAddr + int64 x * 16L
            (readF32 p, readF32 (p + 4L), readF32 (p + 8L), readF32 (p + 12L))
        | DXGI_FORMAT_R8_UNORM ->
            let p = rowAddr + int64 x
            (float (readU8 p) / 255.0, 0.0, 0.0, 1.0)
        | DXGI_FORMAT_R8G8_UNORM ->
            let p = rowAddr + int64 x * 2L
            (float (readU8 p) / 255.0, float (readU8 (p + 1L)) / 255.0, 0.0, 1.0)
        | DXGI_FORMAT_D32_FLOAT | DXGI_FORMAT_R32_FLOAT ->
            let p = rowAddr + int64 x * 4L
            (readF32 p, 0.0, 0.0, 1.0)
        | DXGI_FORMAT_D24_UNORM_S8_UINT ->
            let p = rowAddr + int64 x * 4L
            let d = float (readU32 p &&& 0xFFFFFFu) / 16777215.0
            (d, 0.0, 0.0, 1.0)
        | DXGI_FORMAT_D16_UNORM ->
            let p = rowAddr + int64 x * 2L
            (float (readU16 p) / 65535.0, 0.0, 0.0, 1.0)
        | _ ->
            let p = rowAddr + int64 x * 4L
            (float (readU8 p) / 255.0, float (readU8 (p + 1L)) / 255.0, float (readU8 (p + 2L)) / 255.0, float (readU8 (p + 3L)) / 255.0)

let writeTexel (t: OffHeapTex) (x: int) (y: int) (r: float) (g: float) (b: float) (a: float) (writeMask: int) : unit =
    if t.Addr <> 0L && x >= 0 && y >= 0 && x < t.Width && y < t.Height then
        let rowAddr = t.Addr + int64 y * int64 t.RowPitch
        match t.Format with
        | DXGI_FORMAT_R8G8B8A8_UNORM ->
            let p = rowAddr + int64 x * 4L
            if (writeMask &&& 1) <> 0 then write8 p (quantizeByte r)
            if (writeMask &&& 2) <> 0 then write8 (p + 1L) (quantizeByte g)
            if (writeMask &&& 4) <> 0 then write8 (p + 2L) (quantizeByte b)
            if (writeMask &&& 8) <> 0 then write8 (p + 3L) (quantizeByte a)
        | DXGI_FORMAT_R8G8B8A8_UNORM_SRGB ->
            let p = rowAddr + int64 x * 4L
            if (writeMask &&& 1) <> 0 then write8 p (quantizeByte (srgbEncode (clamp01 r)))
            if (writeMask &&& 2) <> 0 then write8 (p + 1L) (quantizeByte (srgbEncode (clamp01 g)))
            if (writeMask &&& 4) <> 0 then write8 (p + 2L) (quantizeByte (srgbEncode (clamp01 b)))
            if (writeMask &&& 8) <> 0 then write8 (p + 3L) (quantizeByte a)
        | DXGI_FORMAT_B8G8R8A8_UNORM | DXGI_FORMAT_B8G8R8X8_UNORM ->
            let p = rowAddr + int64 x * 4L
            if (writeMask &&& 4) <> 0 then write8 p (quantizeByte b)
            if (writeMask &&& 2) <> 0 then write8 (p + 1L) (quantizeByte g)
            if (writeMask &&& 1) <> 0 then write8 (p + 2L) (quantizeByte r)
            if (writeMask &&& 8) <> 0 then write8 (p + 3L) (quantizeByte a)
        | DXGI_FORMAT_B8G8R8A8_UNORM_SRGB ->
            let p = rowAddr + int64 x * 4L
            if (writeMask &&& 4) <> 0 then write8 p (quantizeByte (srgbEncode (clamp01 b)))
            if (writeMask &&& 2) <> 0 then write8 (p + 1L) (quantizeByte (srgbEncode (clamp01 g)))
            if (writeMask &&& 1) <> 0 then write8 (p + 2L) (quantizeByte (srgbEncode (clamp01 r)))
            if (writeMask &&& 8) <> 0 then write8 (p + 3L) (quantizeByte a)
        | DXGI_FORMAT_R32G32B32A32_FLOAT ->
            let p = rowAddr + int64 x * 16L
            if (writeMask &&& 1) <> 0 then writeF32 p r
            if (writeMask &&& 2) <> 0 then writeF32 (p + 4L) g
            if (writeMask &&& 4) <> 0 then writeF32 (p + 8L) b
            if (writeMask &&& 8) <> 0 then writeF32 (p + 12L) a
        | DXGI_FORMAT_D32_FLOAT ->
            writeF32 (rowAddr + int64 x * 4L) (clamp01 r)
        | DXGI_FORMAT_D24_UNORM_S8_UINT ->
            let p = rowAddr + int64 x * 4L
            let st = readU32 p &&& 0xFF000000u
            let d = uint32 (int (mRound (clamp01 r * 16777215.0))) &&& 0xFFFFFFu
            write32 p (int (st ||| d))
        | DXGI_FORMAT_D16_UNORM ->
            let p = rowAddr + int64 x * 2L
            let d = int (mRound (clamp01 r * 65535.0))
            write16 p d
        | _ ->
            let p = rowAddr + int64 x * 4L
            if (writeMask &&& 1) <> 0 then write8 p (quantizeByte r)
            if (writeMask &&& 2) <> 0 then write8 (p + 1L) (quantizeByte g)
            if (writeMask &&& 4) <> 0 then write8 (p + 2L) (quantizeByte b)
            if (writeMask &&& 8) <> 0 then write8 (p + 3L) (quantizeByte a)

let clearColorTexture (t: OffHeapTex) (r: float) (g: float) (b: float) (a: float) : unit =
    if t.Addr <> 0L then
        for y in 0 .. t.Height - 1 do
            for x in 0 .. t.Width - 1 do
                writeTexel t x y r g b a 15

let clearDepthTexture (t: OffHeapTex) (flags: int) (depth: float) (stencil: int) : unit =
    if t.Addr <> 0L then
        let doDepth = (flags &&& D3D11_CLEAR_DEPTH) <> 0
        let doStencil = (flags &&& D3D11_CLEAR_STENCIL) <> 0
        let dClamped = clamp01 depth
        for y in 0 .. t.Height - 1 do
            let rowAddr = t.Addr + int64 y * int64 t.RowPitch
            for x in 0 .. t.Width - 1 do
                match t.Format with
                | DXGI_FORMAT_D32_FLOAT ->
                    if doDepth then writeF32 (rowAddr + int64 x * 4L) dClamped
                | DXGI_FORMAT_D24_UNORM_S8_UINT ->
                    let p = rowAddr + int64 x * 4L
                    let cur = readU32 p
                    let dBits = if doDepth then uint32 (int (mRound (dClamped * 16777215.0))) &&& 0xFFFFFFu else cur &&& 0xFFFFFFu
                    let sBits = if doStencil then (uint32 (stencil &&& 0xFF) <<< 24) else cur &&& 0xFF000000u
                    write32 p (int (sBits ||| dBits))
                | DXGI_FORMAT_D16_UNORM ->
                    if doDepth then write16 (rowAddr + int64 x * 2L) (int (mRound (dClamped * 65535.0)))
                | _ -> ()

// ---- Texture Sampling (Point + Bilinear, Wrap/Mirror/Clamp/Border) ----------

let private wrapCoord (mode: int) (size: int) (n: int) : int * bool =
    if size <= 0 then (0, true)
    else
        match mode with
        | 1 -> // WRAP
            let r = n % size
            (if r < 0 then r + size else r), false
        | 2 -> // MIRROR
            let p = size * 2
            let r = ((n % p) + p) % p
            (if r < size then r else p - r - 1), false
        | 4 -> // BORDER
            if n < 0 || n >= size then (0, true) else (n, false)
        | _ -> // CLAMP (3) or default
            let c = if n < 0 then 0 elif n >= size then size - 1 else n
            (c, false)

let private sampleTexel (t: OffHeapTex) (s: SamplerCfg) (u: float) (v: float) : Vec4U =
    let fetchAt ix iy =
        let wx, bx = wrapCoord s.AddressU t.Width ix
        let wy, by = wrapCoord s.AddressV t.Height iy
        if bx || by then (s.BorderR, s.BorderG, s.BorderB, s.BorderA)
        else readTexel t wx wy
    let fu = u * float t.Width
    let fv = v * float t.Height
    if not s.LinearFilter then
        let r, g, b, a = fetchAt (int (mFloor fu)) (int (mFloor fv))
        vFloat4 r g b a
    else
        let sx = fu - 0.5
        let sy = fv - 0.5
        let x0 = int (mFloor sx)
        let y0 = int (mFloor sy)
        let tx = sx - float x0
        let ty = sy - float y0
        let r00, g00, b00, a00 = fetchAt x0 y0
        let r10, g10, b10, a10 = fetchAt (x0 + 1) y0
        let r01, g01, b01, a01 = fetchAt x0 (y0 + 1)
        let r11, g11, b11, a11 = fetchAt (x0 + 1) (y0 + 1)
        let lerp a b f = a + (b - a) * f
        let r = lerp (lerp r00 r10 tx) (lerp r01 r11 tx) ty
        let g = lerp (lerp g00 g10 tx) (lerp g01 g11 tx) ty
        let b = lerp (lerp b00 b10 tx) (lerp b01 b11 tx) ty
        let a = lerp (lerp a00 a10 tx) (lerp a01 a11 tx) ty
        vFloat4 r g b a

// ---- IR Shader Interpreter (Exact SSA + Local + Control Flow + Quad) --------

type private ExecLane = {
    Reg: Vec4U[]
    Inputs: Vec4U[]
    Outputs: Vec4U[]
    mutable PC: int
    mutable Steps: int
    mutable Position: Vec4U
    mutable Depth: float
    mutable Front: bool
    mutable Helper: bool
    mutable VertexIndex: uint32
    mutable InstanceIndex: uint32
}

let private makeLane (s: CompiledShader) : ExecLane = {
    Reg = Array.create (max 1 s.Kernel.NextId) (vZero ())
    Inputs = Array.create (max 1 s.InputCount) (vZero ())
    Outputs = Array.create (max 1 s.OutputCount) (vZero ())
    PC = 0
    Steps = 0
    Position = vZero ()
    Depth = 0.0
    Front = true
    Helper = false
    VertexIndex = 0u
    InstanceIndex = 0u
}

let private evalBinScalar (k: ScalarTy) (op: BinOp) (a: uint32) (b: uint32) : uint32 =
    let isF = (k = F32)
    let isI = (k = I32)
    match op with
    | BinOp.Add -> if isF then floatToU32Bits (u32BitsToFloat a + u32BitsToFloat b) else a + b
    | BinOp.Sub -> if isF then floatToU32Bits (u32BitsToFloat a - u32BitsToFloat b) else a - b
    | BinOp.Mul -> if isF then floatToU32Bits (u32BitsToFloat a * u32BitsToFloat b) else a * b
    | BinOp.Div ->
        if isF then floatToU32Bits (u32BitsToFloat a / u32BitsToFloat b)
        elif b = 0u then 0xFFFFFFFFu
        elif isI then uint32 (int a / int b)
        else a / b
    | BinOp.Rem ->
        if isF then floatToU32Bits (u32BitsToFloat a % u32BitsToFloat b)
        elif b = 0u then 0xFFFFFFFFu
        elif isI then uint32 (int a % int b)
        else a % b
    | BinOp.And -> a &&& b
    | BinOp.Or -> a ||| b
    | BinOp.Xor -> a ^^^ b
    | BinOp.Shl -> a <<< (int b &&& 31)
    | BinOp.LShr -> a >>> (int b &&& 31)
    | BinOp.AShr -> uint32 (int a >>> (int b &&& 31))
    | BinOp.Eq ->
        let eq = if isF then u32BitsToFloat a = u32BitsToFloat b else a = b
        if eq then 1u else 0u
    | BinOp.Ne ->
        let ne = if isF then u32BitsToFloat a <> u32BitsToFloat b else a <> b
        if ne then 1u else 0u
    | BinOp.Lt ->
        let lt = if isF then u32BitsToFloat a < u32BitsToFloat b elif isI then int a < int b else a < b
        if lt then 1u else 0u
    | BinOp.Le ->
        let le = if isF then u32BitsToFloat a <= u32BitsToFloat b elif isI then int a <= int b else a <= b
        if le then 1u else 0u
    | BinOp.Gt ->
        let gt = if isF then u32BitsToFloat a > u32BitsToFloat b elif isI then int a > int b else a > b
        if gt then 1u else 0u
    | BinOp.Ge ->
        let ge = if isF then u32BitsToFloat a >= u32BitsToFloat b elif isI then int a >= int b else a >= b
        if ge then 1u else 0u
    | BinOp.Min ->
        if isF then floatToU32Bits (min (u32BitsToFloat a) (u32BitsToFloat b))
        elif isI then uint32 (min (int a) (int b))
        else min a b
    | BinOp.Max ->
        if isF then floatToU32Bits (max (u32BitsToFloat a) (u32BitsToFloat b))
        elif isI then uint32 (max (int a) (int b))
        else max a b
    | BinOp.Pow -> floatToU32Bits (mPow (u32BitsToFloat a) (u32BitsToFloat b))
    | BinOp.Atan2 -> floatToU32Bits (mAtan2 (u32BitsToFloat a) (u32BitsToFloat b))
    | BinOp.Step -> if u32BitsToFloat b < u32BitsToFloat a then floatToU32Bits 0.0 else floatToU32Bits 1.0
    | _ -> 0u

let private evalUnScalar (k: ScalarTy) (op: UnOp) (a: uint32) : uint32 =
    match op with
    | UnOp.Not -> if a = 0u then 1u else 0u
    | UnOp.BitNot -> ~~~a
    | UnOp.Neg -> if k = F32 then floatToU32Bits -(u32BitsToFloat a) else 0u - a
    | UnOp.Abs ->
        if k = F32 then floatToU32Bits (abs (u32BitsToFloat a))
        elif k = I32 && int a < 0 then 0u - a
        else a
    | UnOp.Sign ->
        if k = F32 then
            let f = u32BitsToFloat a
            floatToU32Bits (if f > 0.0 then 1.0 elif f < 0.0 then -1.0 else 0.0)
        elif k = I32 then
            let i = int a
            uint32 (if i > 0 then 1 elif i < 0 then -1 else 0)
        else (if a > 0u then 1u else 0u)
    | UnOp.Sqrt -> floatToU32Bits (mSqrt (u32BitsToFloat a))
    | UnOp.Rsqrt -> floatToU32Bits (1.0 / mSqrt (u32BitsToFloat a))
    | UnOp.Rcp -> floatToU32Bits (1.0 / u32BitsToFloat a)
    | UnOp.Floor -> floatToU32Bits (mFloor (u32BitsToFloat a))
    | UnOp.Ceil -> floatToU32Bits (mCeil (u32BitsToFloat a))
    | UnOp.Trunc -> floatToU32Bits (mTrunc (u32BitsToFloat a))
    | UnOp.Sin -> floatToU32Bits (mSin (u32BitsToFloat a))
    | UnOp.Cos -> floatToU32Bits (mCos (u32BitsToFloat a))
    | UnOp.Exp2 -> floatToU32Bits (mPow 2.0 (u32BitsToFloat a))
    | UnOp.Log2 -> floatToU32Bits (mLog2 (u32BitsToFloat a))
    | UnOp.Tan -> floatToU32Bits (mTan (u32BitsToFloat a))
    | UnOp.Asin -> floatToU32Bits (mAsin (u32BitsToFloat a))
    | UnOp.Acos -> floatToU32Bits (mAcos (u32BitsToFloat a))
    | UnOp.Atan -> floatToU32Bits (mAtan (u32BitsToFloat a))
    | UnOp.Fract ->
        let f = u32BitsToFloat a
        floatToU32Bits (f - mFloor f)
    | UnOp.Round -> floatToU32Bits (mRound (u32BitsToFloat a))
    | UnOp.FToI -> uint32 (int (u32BitsToFloat a))
    | UnOp.FToU -> uint32 (int64 (u32BitsToFloat a))
    | UnOp.IToF -> floatToU32Bits (float (int a))
    | UnOp.UToF -> floatToU32Bits (float a)
    | UnOp.BitcastFToI | UnOp.BitcastFToU | UnOp.BitcastIToF | UnOp.BitcastUToF -> a
    | _ -> a

let private readUniformFromBuf (b: StageBindings) (binding: int) (byteOff: int) (nComps: int) : Vec4U =
    let cbIdx = binding - 152
    if cbIdx < 0 || cbIdx >= b.ConstantBufs.Length then vZero ()
    else
        match b.ConstantBufs.[cbIdx] with
        | None -> vZero ()
        | Some buf ->
            if buf.Addr = 0L || byteOff < 0 then vZero ()
            else
                let mutable v = vZero ()
                for i in 0 .. nComps - 1 do
                    let off = byteOff + i * 4
                    if off >= 0 && off + 4 <= buf.Size then
                        v <- vSet v i (readU32 (buf.Addr + int64 off))
                v

let private getTex (b: StageBindings) (texBinding: int) : OffHeapTex option =
    let slot = texBinding - 8
    if slot >= 0 && slot < b.Textures.Length then b.Textures.[slot] else None

let private getSamp (b: StageBindings) (sampBinding: int) : SamplerCfg =
    let slot = sampBinding - 136
    if slot >= 0 && slot < b.Samplers.Length then
        match b.Samplers.[slot] with Some s -> s | None -> defaultSampler
    else defaultSampler

let private runLaneUntilSync (p: CompiledShader) (b: StageBindings) (lane: ExecLane) : unit =
    let r = lane.Reg
    let code = p.Code
    let jump = p.Jump
    let types = p.Types
    let consts = p.Constants
    let mutable pc = lane.PC
    let mutable pause = false
    while pc < code.Length && not pause do
        lane.Steps <- lane.Steps + 1
        if lane.Steps > 200000 then
            pc <- code.Length
        else
            let mutable next = pc + 1
            match code.[pc] with
            | Instr.Const (v, _, _) -> r.[v] <- consts.[v]
            | Instr.Bin (v, t, op, x, y) ->
                let tx = types.[x]
                let ty = types.[y]
                let nx = tyWidth tx
                let ny = tyWidth ty
                let nt = tyWidth t
                let kx = tyKind tx
                let vx = r.[x]
                let vy = r.[y]
                match op with
                | BinOp.Dot ->
                    let mutable sum = 0.0
                    for i in 0 .. nx - 1 do sum <- sum + vGetF vx i * vGetF vy i
                    r.[v] <- vScalarF sum
                | _ ->
                    let mutable res = vZero ()
                    for i in 0 .. nt - 1 do
                        let ax = vGet vx (if nx = 1 then 0 else i)
                        let by = vGet vy (if ny = 1 then 0 else i)
                        res <- vSet res i (evalBinScalar kx op ax by)
                    r.[v] <- res
            | Instr.Un (v, t, op, x) ->
                let tx = types.[x]
                let kx = tyKind tx
                let nt = tyWidth t
                let vx = r.[x]
                let mutable res = vZero ()
                for i in 0 .. nt - 1 do
                    res <- vSet res i (evalUnScalar kx op (vGet vx i))
                r.[v] <- res
            | Instr.Extract (v, _, x, idx) ->
                r.[v] <- vScalarU (vGet r.[x] idx)
            | Instr.Insert (v, _, x, idx, y) ->
                r.[v] <- vSet r.[x] idx r.[y].X
            | Instr.Compose (v, _, xs) ->
                let mutable a = vZero ()
                let mutable j = 0
                let mutable cur = xs
                while not (List.isEmpty cur) do
                    let x = List.head cur
                    cur <- List.tail cur
                    let w = tyWidth types.[x]
                    let vx = r.[x]
                    for i in 0 .. w - 1 do
                        a <- vSet a j (vGet vx i)
                        j <- j + 1
                r.[v] <- a
            | Instr.Select (v, t, c, x, y) ->
                if tyWidth types.[c] = 1 then
                    r.[v] <- if r.[c].X <> 0u then r.[x] else r.[y]
                else
                    let mutable a = r.[y]
                    let nt = tyWidth t
                    for i in 0 .. nt - 1 do
                        if vGet r.[c] i <> 0u then a <- vSet a i (vGet r.[x] i)
                    r.[v] <- a
            | Instr.AllocLocal (v, _) -> r.[v] <- vZero ()
            | Instr.LoadLocal (v, _, slot) -> r.[v] <- r.[slot]
            | Instr.StoreLocal (slot, x) -> r.[slot] <- r.[x]
            | Instr.LoadInput (v, _, idx) ->
                r.[v] <- if idx >= 0 && idx < lane.Inputs.Length then lane.Inputs.[idx] else vZero ()
            | Instr.StoreOutput (idx, v) ->
                if idx >= 0 && idx < lane.Outputs.Length then lane.Outputs.[idx] <- r.[v]
            | Instr.LoadBuiltin (v, _, btn) ->
                r.[v] <-
                    match btn with
                    | Builtin.VertexIndex -> vScalarU lane.VertexIndex
                    | Builtin.InstanceIndex -> vScalarU lane.InstanceIndex
                    | Builtin.FragCoord -> lane.Position
                    | Builtin.FrontFacing -> vBool lane.Front
                    | _ -> vZero ()
            | Instr.StoreBuiltin (Builtin.Position, x) -> lane.Position <- r.[x]
            | Instr.StoreBuiltin (Builtin.FragDepth, x) -> lane.Depth <- u32BitsToFloat r.[x].X
            | Instr.StoreBuiltin _ -> ()
            | Instr.LoadUniform (v, t, _, binding) ->
                r.[v] <- readUniformFromBuf b binding 0 (tyWidth t)
            | Instr.LoadUniformOffset (v, t, _, binding, offId) ->
                r.[v] <- readUniformFromBuf b binding (int r.[offId].X) (tyWidth t)
            | Instr.SampleTextureWithSampler (v, _, tb, sb, uvId)
            | Instr.SampleTextureLodWithSampler (v, _, tb, sb, uvId, _) ->
                match getTex b tb with
                | Some tex ->
                    let uv = r.[uvId]
                    r.[v] <- sampleTexel tex (getSamp b sb) (u32BitsToFloat uv.X) (u32BitsToFloat uv.Y)
                | None -> r.[v] <- vFloat4 0.0 0.0 0.0 1.0
            | Instr.SampleTexture (v, _, tb, uvId)
            | Instr.SampleTextureLod (v, _, tb, uvId, _) ->
                match getTex b tb with
                | Some tex ->
                    let uv = r.[uvId]
                    r.[v] <- sampleTexel tex defaultSampler (u32BitsToFloat uv.X) (u32BitsToFloat uv.Y)
                | None -> r.[v] <- vFloat4 0.0 0.0 0.0 1.0
            | Instr.TexelFetch (v, _, tb, coordId, _) ->
                match getTex b tb with
                | Some tex ->
                    let c = r.[coordId]
                    let rr, gg, bb, aa = readTexel tex (int c.X) (int c.Y)
                    r.[v] <- vFloat4 rr gg bb aa
                | None -> r.[v] <- vZero ()
            | Instr.TextureSize (v, _, tb, _) ->
                match getTex b tb with
                | Some tex -> r.[v] <- { X = uint32 tex.Width; Y = uint32 tex.Height; Z = 0u; W = 0u }
                | None -> r.[v] <- vZero ()
            | Instr.Dfdx _ | Instr.Dfdy _ ->
                pause <- true
                next <- pc
            | Instr.If (c, _, _) ->
                if r.[c].X = 0u then next <- jump.[pc]
            | Instr.Loop _ -> ()
            | Instr.Break | Instr.Continue -> next <- jump.[pc]
            | Instr.Discard ->
                lane.Helper <- true
                next <- code.Length
            | Instr.Return -> next <- code.Length
            | _ -> ()
            pc <- next
    lane.PC <- pc

let private runShader (p: CompiledShader) (b: StageBindings) (lanes: ExecLane[]) : unit =
    for i in 0 .. lanes.Length - 1 do
        let l = lanes.[i]
        l.PC <- 0
        l.Steps <- 0
        for o in 0 .. l.Outputs.Length - 1 do l.Outputs.[o] <- vZero ()
    let mutable running = true
    while running do
        for i in 0 .. lanes.Length - 1 do runLaneUntilSync p b lanes.[i]
        let pc = lanes.[0].PC
        if pc >= p.Code.Length then
            running <- false
        else
            match p.Code.[pc] with
            | Instr.Dfdx (v, t, x) ->
                let nt = tyWidth t
                for i in 0 .. lanes.Length - 1 do
                    let lo = i &&& ~~~1
                    let hi = min (lanes.Length - 1) (lo + 1)
                    let mutable d = vZero ()
                    for c in 0 .. nt - 1 do
                        d <- vSet d c (floatToU32Bits (vGetF lanes.[hi].Reg.[x] c - vGetF lanes.[lo].Reg.[x] c))
                    lanes.[i].Reg.[v] <- d
                    lanes.[i].PC <- pc + 1
            | Instr.Dfdy (v, t, x) ->
                let nt = tyWidth t
                for i in 0 .. lanes.Length - 1 do
                    let lo = i &&& ~~~2
                    let hi = min (lanes.Length - 1) (lo + 2)
                    let mutable d = vZero ()
                    for c in 0 .. nt - 1 do
                        d <- vSet d c (floatToU32Bits (vGetF lanes.[hi].Reg.[x] c - vGetF lanes.[lo].Reg.[x] c))
                    lanes.[i].Reg.[v] <- d
                    lanes.[i].PC <- pc + 1
            | _ -> running <- false

// ---- Pipeline State Types ---------------------------------------------------

type InputElem = {
    ShaderLocation: int
    InputSlot: int
    Format: int
    ByteOffset: int
    PerInstance: bool
    StepRate: int
}

type ViewportCfg = {
    TopLeftX: float
    TopLeftY: float
    Width: float
    Height: float
    MinDepth: float
    MaxDepth: float
}

type ScissorCfg = {
    Left: int
    Top: int
    Right: int
    Bottom: int
}

type RasterizerCfg = {
    CullMode: int // 1=NONE, 2=FRONT, 3=BACK
    FrontCCW: bool
    ScissorEnable: bool
}

type DepthStencilCfg = {
    DepthEnable: bool
    DepthWriteEnable: bool
    DepthFunc: int // D3D11_COMPARISON_FUNC 1..8
}

type BlendRtCfg = {
    BlendEnable: bool
    SrcBlend: int
    DestBlend: int
    BlendOp: int
    SrcBlendAlpha: int
    DestBlendAlpha: int
    BlendOpAlpha: int
    WriteMask: int
}

type DrawParams = {
    VS: CompiledShader
    PS: CompiledShader option
    InputElems: InputElem[]
    VertexBufs: (OffHeapBuf * int * int) option[] // (buf, stride, baseOffset)
    IndexBuf: (OffHeapBuf * int * int) option     // (buf, dxgiFormat, baseOffset)
    Topology: int
    VSBindings: StageBindings
    PSBindings: StageBindings
    Viewport: ViewportCfg
    Scissor: ScissorCfg
    Rasterizer: RasterizerCfg
    DepthStencil: DepthStencilCfg
    Blend: BlendRtCfg
    BlendFactor: float * float * float * float
    ColorTargets: OffHeapTex option[]
    DepthTarget: OffHeapTex option
    Count: int
    Instances: int
    StartLocation: int
    BaseVertex: int
    StartInstance: int
    Indexed: bool
}

// ---- Depth Compare & Blend Equations ----------------------------------------

let private compareDepth (func: int) (z: float) (cur: float) : bool =
    match func with
    | 1 -> false         // NEVER
    | 2 -> z < cur       // LESS
    | 3 -> z = cur       // EQUAL
    | 4 -> z <= cur      // LESS_EQUAL
    | 5 -> z > cur       // GREATER
    | 6 -> z <> cur      // NOT_EQUAL
    | 7 -> z >= cur      // GREATER_EQUAL
    | _ -> true          // ALWAYS (8)

let private evalBlendFactor (mode: int) (sr: float) (sg: float) (sb: float) (sa: float)
                            (dr: float) (dg: float) (db: float) (da: float)
                            (fr: float) (fg: float) (fb: float) (fa: float) : float * float * float * float =
    match mode with
    | 1 -> (0.0, 0.0, 0.0, 0.0)                                   // ZERO
    | 2 -> (1.0, 1.0, 1.0, 1.0)                                   // ONE
    | 3 -> (sr, sg, sb, sa)                                       // SRC_COLOR
    | 4 -> (1.0 - sr, 1.0 - sg, 1.0 - sb, 1.0 - sa)               // INV_SRC_COLOR
    | 5 -> (sa, sa, sa, sa)                                       // SRC_ALPHA
    | 6 -> (1.0 - sa, 1.0 - sa, 1.0 - sa, 1.0 - sa)               // INV_SRC_ALPHA
    | 7 -> (da, da, da, da)                                       // DEST_ALPHA
    | 8 -> (1.0 - da, 1.0 - da, 1.0 - da, 1.0 - da)               // INV_DEST_ALPHA
    | 9 -> (dr, dg, db, da)                                       // DEST_COLOR
    | 10 -> (1.0 - dr, 1.0 - dg, 1.0 - db, 1.0 - da)              // INV_DEST_COLOR
    | 14 -> (fr, fg, fb, fa)                                      // BLEND_FACTOR
    | 15 -> (1.0 - fr, 1.0 - fg, 1.0 - fb, 1.0 - fa)              // INV_BLEND_FACTOR
    | _ -> (1.0, 1.0, 1.0, 1.0)

let private applyBlendOp (op: int) (a: float) (b: float) : float =
    match op with
    | 1 -> a + b        // ADD
    | 2 -> a - b        // SUBTRACT
    | 3 -> b - a        // REV_SUBTRACT
    | 4 -> min a b      // MIN
    | 5 -> max a b      // MAX
    | _ -> a + b

let private writeFragment (d: DrawParams) (x: int) (y: int) (depth: float) (outputs: Vec4U[]) : unit =
    let depthPass =
        if not d.DepthStencil.DepthEnable then true
        else
            match d.DepthTarget with
            | None -> true
            | Some dt ->
                let z = clamp01 depth
                let curD, _, _, _ = readTexel dt x y
                let ok = compareDepth d.DepthStencil.DepthFunc z curD
                if ok && d.DepthStencil.DepthWriteEnable then
                    writeTexel dt x y z 0.0 0.0 0.0 15
                ok
    if depthPass then
        match d.PS with
        | None -> ()
        | Some ps ->
            let bfR, bfG, bfB, bfA = d.BlendFactor
            for outDecl in ps.Kernel.Outputs do
                let rtIdx = outDecl.Index
                if rtIdx >= 0 && rtIdx < d.ColorTargets.Length then
                    match d.ColorTargets.[rtIdx] with
                    | None -> ()
                    | Some rt ->
                        let raw = outputs.[rtIdx]
                        let sr = u32BitsToFloat raw.X
                        let sg = u32BitsToFloat raw.Y
                        let sb = u32BitsToFloat raw.Z
                        let sa = u32BitsToFloat raw.W
                        let outR, outG, outB, outA =
                            if not d.Blend.BlendEnable then (sr, sg, sb, sa)
                            else
                                let dr, dg, db, da = readTexel rt x y
                                let csr, csg, csb, _ = evalBlendFactor d.Blend.SrcBlend sr sg sb sa dr dg db da bfR bfG bfB bfA
                                let cdr, cdg, cdb, _ = evalBlendFactor d.Blend.DestBlend sr sg sb sa dr dg db da bfR bfG bfB bfA
                                let _, _, _, csa = evalBlendFactor d.Blend.SrcBlendAlpha sr sg sb sa dr dg db da bfR bfG bfB bfA
                                let _, _, _, cda = evalBlendFactor d.Blend.DestBlendAlpha sr sg sb sa dr dg db da bfR bfG bfB bfA
                                let r' = applyBlendOp d.Blend.BlendOp (sr * csr) (dr * cdr)
                                let g' = applyBlendOp d.Blend.BlendOp (sg * csg) (dg * cdg)
                                let b' = applyBlendOp d.Blend.BlendOp (sb * csb) (db * cdb)
                                let a' = applyBlendOp d.Blend.BlendOpAlpha (sa * csa) (da * cda)
                                (r', g', b', a')
                        writeTexel rt x y outR outG outB outA d.Blend.WriteMask

// ---- Vertex Fetch, Clipping, Projection & Triangle Rasterization ------------

type private ClipVert = {
    X: float
    Y: float
    Z: float
    W: float
    Vary: Vec4U[]
}

let private readVertexAttr (buf: OffHeapBuf) (offset: int) (fmt: int) : Vec4U =
    let sz = dxgiFormatBytes fmt
    if buf.Addr = 0L || offset < 0 || offset + sz > buf.Size then vZero ()
    else
        let p = buf.Addr + int64 offset
        match fmt with
        | DXGI_FORMAT_R32G32B32A32_FLOAT
        | DXGI_FORMAT_R32G32B32A32_UINT
        | DXGI_FORMAT_R32G32B32A32_SINT ->
            { X = readU32 p; Y = readU32 (p + 4L); Z = readU32 (p + 8L); W = readU32 (p + 12L) }
        | DXGI_FORMAT_R32G32B32_FLOAT
        | DXGI_FORMAT_R32G32B32_UINT
        | DXGI_FORMAT_R32G32B32_SINT ->
            { X = readU32 p; Y = readU32 (p + 4L); Z = readU32 (p + 8L); W = floatToU32Bits 1.0 }
        | DXGI_FORMAT_R32G32_FLOAT
        | DXGI_FORMAT_R32G32_UINT
        | DXGI_FORMAT_R32G32_SINT ->
            { X = readU32 p; Y = readU32 (p + 4L); Z = 0u; W = floatToU32Bits 1.0 }
        | DXGI_FORMAT_R32_FLOAT
        | DXGI_FORMAT_R32_UINT
        | DXGI_FORMAT_R32_SINT ->
            { X = readU32 p; Y = 0u; Z = 0u; W = floatToU32Bits 1.0 }
        | DXGI_FORMAT_R8G8B8A8_UNORM ->
            vFloat4 (float (readU8 p) / 255.0) (float (readU8 (p + 1L)) / 255.0)
                    (float (readU8 (p + 2L)) / 255.0) (float (readU8 (p + 3L)) / 255.0)
        | DXGI_FORMAT_B8G8R8A8_UNORM ->
            vFloat4 (float (readU8 (p + 2L)) / 255.0) (float (readU8 (p + 1L)) / 255.0)
                    (float (readU8 p) / 255.0) (float (readU8 (p + 3L)) / 255.0)
        | _ -> vZero ()

let private fetchVertex (d: DrawParams) (vsLanes: ExecLane[]) (instanceId: int) (rawIndex: int) : ClipVert =
    let lane = vsLanes.[0]
    let vertexId =
        if not d.Indexed then rawIndex
        else
            match d.IndexBuf with
            | None -> rawIndex
            | Some (ib, fmt, baseOff) ->
                let stride = if fmt = DXGI_FORMAT_R16_UINT then 2 else 4
                let off = baseOff + rawIndex * stride
                if ib.Addr = 0L || off < 0 || off + stride > ib.Size then 0
                elif stride = 2 then readU16 (ib.Addr + int64 off) + d.BaseVertex
                else int (readU32 (ib.Addr + int64 off)) + d.BaseVertex
    lane.VertexIndex <- uint32 vertexId
    lane.InstanceIndex <- uint32 instanceId
    lane.Position <- vZero ()
    for i in 0 .. lane.Inputs.Length - 1 do lane.Inputs.[i] <- vZero ()
    for el in d.InputElems do
        if el.ShaderLocation >= 0 && el.ShaderLocation < lane.Inputs.Length && el.InputSlot >= 0 && el.InputSlot < d.VertexBufs.Length then
            match d.VertexBufs.[el.InputSlot] with
            | Some (vb, stride, baseOff) ->
                let elemIdx =
                    if el.PerInstance then
                        let step = if el.StepRate > 0 then el.StepRate else 1
                        instanceId / step
                    else vertexId
                let addrOff = baseOff + elemIdx * stride + el.ByteOffset
                lane.Inputs.[el.ShaderLocation] <- readVertexAttr vb addrOff el.Format
            | None -> ()
    runShader d.VS d.VSBindings vsLanes
    let p = lane.Position
    let varyCopy = Array.zeroCreate<Vec4U> lane.Outputs.Length
    for i in 0 .. lane.Outputs.Length - 1 do varyCopy.[i] <- lane.Outputs.[i]
    { X = u32BitsToFloat p.X; Y = u32BitsToFloat p.Y; Z = u32BitsToFloat p.Z; W = u32BitsToFloat p.W; Vary = varyCopy }

let private clipDist (v: ClipVert) (plane: int) : float =
    match plane with
    | 0 -> v.W + v.X
    | 1 -> v.W - v.X
    | 2 -> v.W + v.Y
    | 3 -> v.W - v.Y
    | 4 -> v.Z
    | _ -> v.W - v.Z

let private lerpVert (a: ClipVert) (b: ClipVert) (t: float) : ClipVert =
    let n = a.Vary.Length
    let outV = Array.zeroCreate<Vec4U> n
    for i in 0 .. n - 1 do
        let va = a.Vary.[i]
        let vb = b.Vary.[i]
        outV.[i] <-
            vFloat4
                (u32BitsToFloat va.X + (u32BitsToFloat vb.X - u32BitsToFloat va.X) * t)
                (u32BitsToFloat va.Y + (u32BitsToFloat vb.Y - u32BitsToFloat va.Y) * t)
                (u32BitsToFloat va.Z + (u32BitsToFloat vb.Z - u32BitsToFloat va.Z) * t)
                (u32BitsToFloat va.W + (u32BitsToFloat vb.W - u32BitsToFloat va.W) * t)
    { X = a.X + (b.X - a.X) * t
      Y = a.Y + (b.Y - a.Y) * t
      Z = a.Z + (b.Z - a.Z) * t
      W = a.W + (b.W - a.W) * t
      Vary = outV }

// Screen-space projected vertex: D3D11 NDC +Y is UP -> screen +Y is DOWN!
[<Struct>]
type private ScreenVert = {
    SX: float
    SY: float
    SZ: float
    InvW: float
}

let private projectD3D11 (vp: ViewportCfg) (v: ClipVert) : ScreenVert =
    let invW = 1.0 / v.W
    let ndcX = v.X * invW
    let ndcY = v.Y * invW
    let ndcZ = v.Z * invW
    { SX = vp.TopLeftX + (ndcX + 1.0) * 0.5 * vp.Width
      SY = vp.TopLeftY + (1.0 - ndcY) * 0.5 * vp.Height
      SZ = vp.MinDepth + ndcZ * (vp.MaxDepth - vp.MinDepth)
      InvW = invW }

let private rasterizeTriangle (d: DrawParams) (fsLanes: ExecLane[]) (rtW: int) (rtH: int)
                              (provoking: ClipVert) (a: ClipVert) (b: ClipVert) (c: ClipVert) : unit =
    let pa = projectD3D11 d.Viewport a
    let pb = projectD3D11 d.Viewport b
    let pc = projectD3D11 d.Viewport c
    if pa.InvW > 0.0 && pb.InvW > 0.0 && pc.InvW > 0.0
       && isFinite pa.SX && isFinite pa.SY && isFinite pb.SX && isFinite pb.SY && isFinite pc.SX && isFinite pc.SY then
        // Signed 2x area in screen space (+X right, +Y down): CW > 0, CCW < 0
        let area = (pb.SX - pa.SX) * (pc.SY - pa.SY) - (pb.SY - pa.SY) * (pc.SX - pa.SX)
        let isFront = if d.Rasterizer.FrontCCW then area < 0.0 else area > 0.0
        let culled =
            area = 0.0
            || (d.Rasterizer.CullMode = 2 && isFront)
            || (d.Rasterizer.CullMode = 3 && not isFront)
        if not culled then
            // Ensure positive-area vertex ordering (v0, v1, v2)
            let v0, p0, v1, p1, v2, p2, posArea =
                if area > 0.0 then a, pa, b, pb, c, pc, area
                else a, pa, c, pc, b, pb, -area
            let invArea = 1.0 / posArea
            // Top-left edge flags (in +Y-down screen space with positive CW winding)
            let isTopLeft (ax: float) (ay: float) (bx: float) (by: float) =
                (by < ay) || (by = ay && bx > ax)
            let tl0 = isTopLeft p1.SX p1.SY p2.SX p2.SY
            let tl1 = isTopLeft p2.SX p2.SY p0.SX p0.SY
            let tl2 = isTopLeft p0.SX p0.SY p1.SX p1.SY

            let scLeft, scTop, scRight, scBottom =
                if d.Rasterizer.ScissorEnable then
                    max 0 d.Scissor.Left, max 0 d.Scissor.Top, min rtW d.Scissor.Right, min rtH d.Scissor.Bottom
                else 0, 0, rtW, rtH
            let minX = max scLeft (int (mFloor (min p0.SX (min p1.SX p2.SX))))
            let minY = max scTop (int (mFloor (min p0.SY (min p1.SY p2.SY))))
            let maxX = min scRight (int (mCeil (max p0.SX (max p1.SX p2.SX))))
            let maxY = min scBottom (int (mCeil (max p0.SY (max p1.SY p2.SY))))
            if minX < maxX && minY < maxY then
                let edgeFn (ax: float) (ay: float) (bx: float) (by: float) (px: float) (py: float) =
                    (bx - ax) * (py - ay) - (by - ay) * (px - ax)
                let fillLane (lane: ExecLane) (fx: float) (fy: float) (w0: float) (w1: float) (w2: float) =
                    let z = w0 * p0.SZ + w1 * p1.SZ + w2 * p2.SZ
                    let iw = w0 * p0.InvW + w1 * p1.InvW + w2 * p2.InvW
                    let w = if iw > 0.0 then 1.0 / iw else 1.0
                    lane.Position <- vFloat4 fx fy z iw
                    lane.Depth <- z
                    lane.Front <- isFront
                    match d.PS with
                    | Some ps ->
                        for inp in ps.Kernel.Inputs do
                            let j = inp.Index
                            if j >= 0 && j < lane.Inputs.Length && j < v0.Vary.Length then
                                if tyKind inp.Ty <> F32 then
                                    lane.Inputs.[j] <- provoking.Vary.[j]
                                else
                                    let a0 = v0.Vary.[j]
                                    let a1 = v1.Vary.[j]
                                    let a2 = v2.Vary.[j]
                                    let k0 = w0 * p0.InvW * w
                                    let k1 = w1 * p1.InvW * w
                                    let k2 = w2 * p2.InvW * w
                                    lane.Inputs.[j] <-
                                        vFloat4
                                            (u32BitsToFloat a0.X * k0 + u32BitsToFloat a1.X * k1 + u32BitsToFloat a2.X * k2)
                                            (u32BitsToFloat a0.Y * k0 + u32BitsToFloat a1.Y * k1 + u32BitsToFloat a2.Y * k2)
                                            (u32BitsToFloat a0.Z * k0 + u32BitsToFloat a1.Z * k1 + u32BitsToFloat a2.Z * k2)
                                            (u32BitsToFloat a0.W * k0 + u32BitsToFloat a1.W * k1 + u32BitsToFloat a2.W * k2)
                    | None -> ()
                let step = if fsLanes.Length = 4 then 2 else 1
                let startY = (minY / step) * step
                let startX = (minX / step) * step
                let mutable y = startY
                while y < maxY do
                    let mutable x = startX
                    while x < maxX do
                        if fsLanes.Length = 0 then
                            let fx = float x + 0.5
                            let fy = float y + 0.5
                            let e0 = edgeFn p1.SX p1.SY p2.SX p2.SY fx fy
                            let e1 = edgeFn p2.SX p2.SY p0.SX p0.SY fx fy
                            let e2 = edgeFn p0.SX p0.SY p1.SX p1.SY fx fy
                            let inside =
                                (e0 > 0.0 || (e0 = 0.0 && tl0))
                                && (e1 > 0.0 || (e1 = 0.0 && tl1))
                                && (e2 > 0.0 || (e2 = 0.0 && tl2))
                            if inside && x >= minX && y >= minY then
                                let z = (e0 * p0.SZ + e1 * p1.SZ + e2 * p2.SZ) * invArea
                                writeFragment d x y z [||]
                        else
                            let mutable anyActive = false
                            for i in 0 .. fsLanes.Length - 1 do
                                let ix = x + (i % 2)
                                let iy = y + (i / 2)
                                let fx = float ix + 0.5
                                let fy = float iy + 0.5
                                let e0 = edgeFn p1.SX p1.SY p2.SX p2.SY fx fy
                                let e1 = edgeFn p2.SX p2.SY p0.SX p0.SY fx fy
                                let e2 = edgeFn p0.SX p0.SY p1.SX p1.SY fx fy
                                let inside =
                                    ix >= minX && ix < maxX && iy >= minY && iy < maxY
                                    && (e0 > 0.0 || (e0 = 0.0 && tl0))
                                    && (e1 > 0.0 || (e1 = 0.0 && tl1))
                                    && (e2 > 0.0 || (e2 = 0.0 && tl2))
                                fsLanes.[i].Helper <- not inside
                                if inside then anyActive <- true
                                if inside || step = 2 then
                                    fillLane fsLanes.[i] fx fy (e0 * invArea) (e1 * invArea) (e2 * invArea)
                            if anyActive then
                                match d.PS with
                                | Some ps ->
                                    runShader ps d.PSBindings fsLanes
                                    for i in 0 .. fsLanes.Length - 1 do
                                        let l = fsLanes.[i]
                                        if not l.Helper then
                                            writeFragment d (x + (i % 2)) (y + (i / 2)) l.Depth l.Outputs
                                | None -> ()
                        x <- x + step
                    y <- y + step

/// Execute a full D3D11 draw call using `rbt-gpu`'s Common IR shaders & off-heap `EnvBuf` storage.
let executeDraw (d: DrawParams) : unit =
    // Determine render target dimensions
    let mutable rtW = 0
    let mutable rtH = 0
    for i in 0 .. d.ColorTargets.Length - 1 do
        if rtW = 0 then
            match d.ColorTargets.[i] with
            | Some rt -> rtW <- rt.Width; rtH <- rt.Height
            | None -> ()
    if rtW = 0 then
        match d.DepthTarget with
        | Some dt -> rtW <- dt.Width; rtH <- dt.Height
        | None -> ()
    if rtW > 0 && rtH > 0 && d.Count > 0 && d.Instances > 0 then
        let vsLanes = [| makeLane d.VS |]
        let fsLanes =
            match d.PS with
            | None -> [||]
            | Some ps ->
                let n = if ps.UsesQuad then 4 else 1
                Array.init n (fun _ -> makeLane ps)

        let clipAndDrawTriangle (a: ClipVert) (b: ClipVert) (c: ClipVert) =
            let mutable poly = [| a; b; c |]
            for plane in 0 .. 5 do
                if poly.Length >= 3 then
                    let mutable needsClip = false
                    for i in 0 .. poly.Length - 1 do
                        if clipDist poly.[i] plane < 0.0 then needsClip <- true
                    if needsClip then
                        let clipped = ResizeArray<ClipVert>()
                        let mutable prev = poly.[poly.Length - 1]
                        for i in 0 .. poly.Length - 1 do
                            let cur = poly.[i]
                            let d0 = clipDist prev plane
                            let d1 = clipDist cur plane
                            if d0 >= 0.0 && d1 < 0.0 then
                                clipped.Add (lerpVert prev cur (d0 / (d0 - d1)))
                            elif d1 >= 0.0 && d0 < 0.0 then
                                clipped.Add (lerpVert cur prev (d1 / (d1 - d0)))
                            if d1 >= 0.0 then clipped.Add cur
                            prev <- cur
                        poly <- clipped.ToArray()
            for i in 2 .. poly.Length - 1 do
                rasterizeTriangle d fsLanes rtW rtH a poly.[0] poly.[i - 1] poly.[i]

        for inst in 0 .. d.Instances - 1 do
            let instId = d.StartInstance + inst
            let getV i = fetchVertex d vsLanes instId (d.StartLocation + i)
            match d.Topology with
            | D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST ->
                let mutable i = 0
                while i + 2 < d.Count do
                    clipAndDrawTriangle (getV i) (getV (i + 1)) (getV (i + 2))
                    i <- i + 3
            | D3D11_PRIMITIVE_TOPOLOGY_TRIANGLESTRIP ->
                if d.Count >= 3 then
                    let mutable v0 = getV 0
                    let mutable v1 = getV 1
                    for i in 2 .. d.Count - 1 do
                        let v2 = getV i
                        if (i % 2) = 0 then clipAndDrawTriangle v0 v1 v2
                        else clipAndDrawTriangle v0 v2 v1
                        v0 <- v1
                        v1 <- v2
            | _ -> ()
