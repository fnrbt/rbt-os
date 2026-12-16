/// AMD GCN gfx9 (Vega: gfx902 Raven/Picasso, gfx90c Renoir/Cezanne) compute
/// emulator: wave64 waves, workgroups with LDS and s_barrier, and a
/// register-level dispatch API for the fakeamd MEC model (track AV).
///
/// Semantics: AMD "Vega" Instruction Set Architecture reference guide
/// (2017) + LLVM AMDGPU; validated by running LLVM-compiled kernels against
/// CPU references (tools/amd/check.sh).  Deterministic: no threads, no
/// clocks; Step(budget) resumes exactly where it stopped.
///
/// NativeAOT-safe: no printf-family formatting, no reflection.
module Gpu.Amd.AmdEmu9

open System
open System.Collections.Generic
open Gpu.Amd.AmdIsa

/// A memory fault (GPUVM VA of the access).
exception GpuFault of va: uint64 * write: bool

/// Shader-visible memory of the dispatching VMID (GPUVM virtual addresses).
/// Implementations translate per page and raise GpuFault on a bad access.
type IGpuMem =
    abstract Read: va: uint64 * dst: Span<byte> -> unit
    abstract Write: va: uint64 * src: ReadOnlySpan<byte> -> unit

/// Flat test memory: [Base, Base + Bytes.Length).
type FlatMem(baseVa: uint64, bytes: byte[]) =
    member _.Bytes = bytes
    member _.Base = baseVa
    interface IGpuMem with
        member _.Read(va, dst) =
            let off = int64 (va - baseVa)
            if va < baseVa || off + int64 dst.Length > int64 bytes.Length then raise (GpuFault(va, false))
            Span<byte>(bytes, int off, dst.Length).CopyTo dst
        member _.Write(va, src) =
            let off = int64 (va - baseVa)
            if va < baseVa || off + int64 src.Length > int64 bytes.Length then raise (GpuFault(va, true))
            src.CopyTo(Span<byte>(bytes, int off, src.Length))

let private rd32 (m: IGpuMem) (va: uint64) =
    let b = Array.zeroCreate<byte> 4
    m.Read(va, Span<byte>(b))
    BitConverter.ToUInt32(b, 0)

let private wr32 (m: IGpuMem) (va: uint64) (v: uint32) =
    m.Write(va, ReadOnlySpan<byte>(BitConverter.GetBytes v))

/// Register-level dispatch state, as the CP/MEC sees it after SET_SH_REG +
/// DISPATCH_DIRECT (register names from amdgpu gc_9_x headers).
type Dispatch = {
    Gen: Gen
    /// (COMPUTE_PGM_HI << 32 | COMPUTE_PGM_LO) << 8
    PgmAddr: uint64
    /// COMPUTE_PGM_RSRC1 (VGPRS, SGPRS, FLOAT_MODE, ...)
    Rsrc1: uint32
    /// COMPUTE_PGM_RSRC2 (SCRATCH_EN, USER_SGPR, TGID_X/Y/Z_EN, TG_SIZE_EN, TIDIG_COMP_CNT, LDS_SIZE)
    Rsrc2: uint32
    /// COMPUTE_USER_DATA_0..15
    UserData: uint32[]
    /// COMPUTE_NUM_THREAD_X/Y/Z (workgroup size)
    NumThreadX: int; NumThreadY: int; NumThreadZ: int
    /// COMPUTE_START_X/Y/Z (first workgroup id)
    StartX: int; StartY: int; StartZ: int
    /// DISPATCH_DIRECT DIM_X/Y/Z (workgroup counts; USE_THREAD_DIMENSIONS=0)
    DimX: int; DimY: int; DimZ: int
    /// SH_MEM_BASES of the VMID: [15:0] PRIVATE_BASE, [31:16] SHARED_BASE
    /// (aperture = base << 48).  0 disables the apertures.
    ShMemBases: uint32
    /// Scratch: per-wave bytes (COMPUTE_TMPRING_SIZE.WAVESIZE * 1024) and base VA.
    ScratchWaveBytes: int
    ScratchBase: uint64
}

let defaultDispatch = {
    Gen = Gen.Gfx9; PgmAddr = 0UL; Rsrc1 = 0u; Rsrc2 = 0u; UserData = Array.zeroCreate 16
    NumThreadX = 64; NumThreadY = 1; NumThreadZ = 1; StartX = 0; StartY = 0; StartZ = 0
    DimX = 1; DimY = 1; DimZ = 1; ShMemBases = 0u; ScratchWaveBytes = 0; ScratchBase = 0UL }

/// RSRC2 fields (gc_9_0 COMPUTE_PGM_RSRC2).
let rsrc2 (scratchEn: bool) (userSgpr: int) (tgidX: bool) (tgidY: bool) (tgidZ: bool) (tgSize: bool) (tidigCnt: int) (ldsSize: int) =
    (if scratchEn then 1u else 0u) ||| (uint32 userSgpr <<< 1) ||| (if tgidX then 1u <<< 7 else 0u)
    ||| (if tgidY then 1u <<< 8 else 0u) ||| (if tgidZ then 1u <<< 9 else 0u) ||| (if tgSize then 1u <<< 10 else 0u)
    ||| (uint32 tidigCnt <<< 11) ||| (uint32 ldsSize <<< 15)

type StepResult =
    | Running
    | Completed of steps: int64
    | Fault of va: uint64 * write: bool * pc: uint64
    | Hung of reason: string

// --- wave state -------------------------------------------------------------

[<AllowNullLiteral>]
type Wave(lds: byte[]) =
    member val Sgpr : uint32[] = Array.zeroCreate 128
    /// VGPR file, index v * 64 + lane
    member val Vgpr : uint32[] = Array.zeroCreate (256 * 64)
    member val Scc = false with get, set
    member val Pc = 0UL with get, set
    member val Done = false with get, set
    member val AtBarrier = false with get, set
    member val ScratchBase = 0UL with get, set
    member _.Lds = lds
    member w.Exec
        with get () = uint64 w.Sgpr.[126] ||| (uint64 w.Sgpr.[127] <<< 32)
        and set (v: uint64) = w.Sgpr.[126] <- uint32 v; w.Sgpr.[127] <- uint32 (v >>> 32)
    member w.Vcc
        with get () = uint64 w.Sgpr.[106] ||| (uint64 w.Sgpr.[107] <<< 32)
        and set (v: uint64) = w.Sgpr.[106] <- uint32 v; w.Sgpr.[107] <- uint32 (v >>> 32)

/// Per-dispatch context shared by the compiled instructions.
type Ctx = {
    Mem: IGpuMem
    D: Dispatch
}

let inline private f32 (u: uint32) = BitConverter.UInt32BitsToSingle u
let inline private u32 (f: float32) = BitConverter.SingleToUInt32Bits f
let inline private f64 (u: uint64) = BitConverter.UInt64BitsToDouble u
let inline private u64 (f: float) = BitConverter.DoubleToUInt64Bits f

let private inlineF32 (f: int) : uint32 =
    match f with
    | 240 -> 0x3f000000u | 241 -> 0xbf000000u | 242 -> 0x3f800000u | 243 -> 0xbf800000u
    | 244 -> 0x40000000u | 245 -> 0xc0000000u | 246 -> 0x40800000u | 247 -> 0xc0800000u
    | 248 -> 0x3e22f983u | _ -> 0u

let private inlineF64 (f: int) : uint64 =
    match f with
    | 240 -> u64 0.5 | 241 -> u64 -0.5 | 242 -> u64 1.0 | 243 -> u64 -1.0
    | 244 -> u64 2.0 | 245 -> u64 -2.0 | 246 -> u64 4.0 | 247 -> u64 -4.0
    | 248 -> 0x3fc45f306dc9c882UL | _ -> 0UL

let private aperture (c: Ctx) (shared: bool) =
    let b = if shared then (c.D.ShMemBases >>> 16) &&& 0xFFFFu else c.D.ShMemBases &&& 0xFFFFu
    uint64 b <<< 48

/// 32-bit read of a unified source selector on one lane.
let inline private src32 (c: Ctx) (w: Wave) (lit: uint32) (f: int) (lane: int) : uint32 =
    if f >= 256 then w.Vgpr.[(f - 256) * 64 + lane]
    elif f < 128 then w.Sgpr.[f]
    elif f <= 192 then uint32 (f - 128)
    elif f <= 208 then uint32 (192 - f)
    elif f = 255 then lit
    elif f >= 240 && f <= 248 then inlineF32 f
    else
        match f with
        | 235 -> uint32 (aperture c true >>> 32)
        | 236 -> uint32 ((aperture c true >>> 32) + 0xFFFFUL)
        | 237 -> uint32 (aperture c false >>> 32)
        | 238 -> uint32 ((aperture c false >>> 32) + 0xFFFFUL)
        | 251 -> if w.Vcc = 0UL then 1u else 0u
        | 252 -> if w.Exec = 0UL then 1u else 0u
        | 253 -> if w.Scc then 1u else 0u
        | _ -> 0u

/// 64-bit read (register pairs; inline ints sign-extend; inline floats are f64 for float ops).
let private src64 (c: Ctx) (w: Wave) (lit: uint32) (isFloat: bool) (f: int) (lane: int) : uint64 =
    if f >= 256 then uint64 w.Vgpr.[(f - 256) * 64 + lane] ||| (uint64 w.Vgpr.[(f - 255) * 64 + lane] <<< 32)
    elif f < 128 then uint64 w.Sgpr.[f] ||| (uint64 w.Sgpr.[f + 1] <<< 32)
    elif f <= 192 then uint64 (f - 128)
    elif f <= 208 then uint64 (int64 (192 - f))
    elif f = 255 then (if isFloat then uint64 lit <<< 32 else uint64 lit)
    elif f >= 240 && f <= 248 then (if isFloat then inlineF64 f else uint64 (inlineF32 f))
    else
        match f with
        | 235 -> aperture c true
        | 237 -> aperture c false
        | _ -> uint64 (src32 c w lit f lane)

let private writeS64 (w: Wave) (sdst: int) (v: uint64) =
    w.Sgpr.[sdst] <- uint32 v
    w.Sgpr.[sdst + 1] <- uint32 (v >>> 32)

let inline private writeS32 (w: Wave) (sdst: int) (v: uint32) =
    if sdst < 128 then w.Sgpr.[sdst] <- v

// --- float helpers ----------------------------------------------------------

/// IEEE minNum/maxNum as the gfx9 VALU does (a NaN operand yields the other).
let private fmin (a: float32) (b: float32) =
    if Single.IsNaN a then b elif Single.IsNaN b then a
    elif a = 0.0f && b = 0.0f then (if Single.IsNegative a then a else b)
    else min a b
let private fmax (a: float32) (b: float32) =
    if Single.IsNaN a then b elif Single.IsNaN b then a
    elif a = 0.0f && b = 0.0f then (if Single.IsNegative a then b else a)
    else max a b

let private cvtU32 (f: float32) : uint32 =
    if Single.IsNaN f then 0u elif f <= 0.0f then 0u elif f >= 4294967295.0f then 0xFFFFFFFFu else uint32 f
let private cvtI32 (f: float32) : uint32 =
    if Single.IsNaN f then 0u elif f <= -2147483648.0f then 0x80000000u elif f >= 2147483647.0f then 0x7FFFFFFFu else uint32 (int f)

let private bfe (x: uint32) (off: uint32) (width: uint32) (signed: bool) =
    let o = int (off &&& 31u)
    let wdt = int (width &&& 31u)
    if wdt = 0 then 0u
    elif signed then
        if o + wdt < 32 then uint32 ((int x <<< (32 - o - wdt)) >>> (32 - wdt))
        else uint32 (int x >>> o)
    else
        if o + wdt < 32 then (x <<< (32 - o - wdt)) >>> (32 - wdt)
        else x >>> o

let private popcnt (x: uint64) = Numerics.BitOperations.PopCount x

// --- compiled instruction ---------------------------------------------------

type Compiled = Wave -> unit

/// Strip the encoding suffix: v_add_u32_e32 -> v_add_u32.
let private baseName (mn: string) =
    if mn.EndsWith "_e32" || mn.EndsWith "_e64" || mn.EndsWith "_dpp" then mn.Substring(0, mn.Length - 4)
    elif mn.EndsWith "_sdwa" then mn.Substring(0, mn.Length - 5)
    else mn

exception Unimplemented of string

let private isFloatName (n: string) =
    n.Contains "_f32" || n.Contains "_f64" || n.Contains "_f16"

/// Lane loop over EXEC.
let inline private forLanes (w: Wave) ([<InlineIfLambda>] body: int -> unit) =
    let mutable e = w.Exec
    while e <> 0UL do
        let lane = Numerics.BitOperations.TrailingZeroCount e
        body lane
        e <- e &&& (e - 1UL)

/// Binary integer / float op on 32-bit lanes: name -> (a, b) -> result.
let private alu2 (n: string) : (uint32 -> uint32 -> uint32) option =
    let fl (op: float32 -> float32 -> float32) = Some (fun a b -> u32 (op (f32 a) (f32 b)))
    match n with
    | "v_add_f32" -> fl (+)
    | "v_sub_f32" -> fl (-)
    | "v_subrev_f32" -> fl (fun a b -> b - a)
    | "v_mul_f32" | "v_mul_legacy_f32" -> fl (*)
    | "v_min_f32" -> fl fmin
    | "v_max_f32" -> fl fmax
    | "v_mul_i32_i24" -> Some (fun a b -> uint32 (((int a <<< 8) >>> 8) * ((int b <<< 8) >>> 8)))
    | "v_mul_hi_i32_i24" -> Some (fun a b -> uint32 ((int64 ((int a <<< 8) >>> 8) * int64 ((int b <<< 8) >>> 8)) >>> 32))
    | "v_mul_u32_u24" -> Some (fun a b -> (a &&& 0xFFFFFFu) * (b &&& 0xFFFFFFu))
    | "v_mul_hi_u32_u24" -> Some (fun a b -> uint32 ((uint64 (a &&& 0xFFFFFFu) * uint64 (b &&& 0xFFFFFFu)) >>> 32))
    | "v_min_i32" | "s_min_i32" -> Some (fun a b -> uint32 (min (int a) (int b)))
    | "v_max_i32" | "s_max_i32" -> Some (fun a b -> uint32 (max (int a) (int b)))
    | "v_min_u32" | "s_min_u32" -> Some (fun a b -> min a b)
    | "v_max_u32" | "s_max_u32" -> Some (fun a b -> max a b)
    | "v_lshrrev_b32" -> Some (fun a b -> b >>> int (a &&& 31u))
    | "v_ashrrev_i32" -> Some (fun a b -> uint32 (int b >>> int (a &&& 31u)))
    | "v_lshlrev_b32" -> Some (fun a b -> b <<< int (a &&& 31u))
    | "v_lshr_b32" -> Some (fun a b -> a >>> int (b &&& 31u))
    | "v_ashr_i32" -> Some (fun a b -> uint32 (int a >>> int (b &&& 31u)))
    | "v_lshl_b32" -> Some (fun a b -> a <<< int (b &&& 31u))
    | "v_and_b32" -> Some (&&&)
    | "v_or_b32" -> Some (|||)
    | "v_xor_b32" -> Some (^^^)
    | "v_add_u32" -> Some (+)
    | "v_sub_u32" -> Some (-)
    | "v_subrev_u32" -> Some (fun a b -> b - a)
    | "v_mul_lo_u32" | "v_mul_lo_i32" -> Some (*)
    | "v_mul_hi_u32" -> Some (fun a b -> uint32 ((uint64 a * uint64 b) >>> 32))
    | "v_mul_hi_i32" -> Some (fun a b -> uint32 ((int64 (int a) * int64 (int b)) >>> 32))
    | "v_bfm_b32" -> Some (fun a b -> ((1u <<< int (a &&& 31u)) - 1u) <<< int (b &&& 31u))
    | "v_bcnt_u32_b32" -> Some (fun a b -> uint32 (Numerics.BitOperations.PopCount a) + b)
    | "v_ldexp_f32" -> Some (fun a b -> u32 (float32 (Math.ScaleB(float (f32 a), int b))))
    | "v_cvt_pkrtz_f16_f32" -> Some (fun a b -> uint32 (BitConverter.HalfToUInt16Bits(Half.op_Explicit (f32 a))) ||| (uint32 (BitConverter.HalfToUInt16Bits(Half.op_Explicit (f32 b))) <<< 16))
    | "v_pack_b32_f16" -> Some (fun a b -> (a &&& 0xFFFFu) ||| (b <<< 16))
    | "v_add_u16" -> Some (fun a b -> (a + b) &&& 0xFFFFu)
    | "v_sub_u16" -> Some (fun a b -> (a - b) &&& 0xFFFFu)
    | "v_subrev_u16" -> Some (fun a b -> (b - a) &&& 0xFFFFu)
    | "v_mul_lo_u16" -> Some (fun a b -> (a * b) &&& 0xFFFFu)
    | "v_lshlrev_b16" -> Some (fun a b -> ((b &&& 0xFFFFu) <<< int (a &&& 15u)) &&& 0xFFFFu)
    | "v_lshrrev_b16" -> Some (fun a b -> (b &&& 0xFFFFu) >>> int (a &&& 15u))
    | "v_ashrrev_i16" -> Some (fun a b -> uint32 (int (int16 (uint16 b)) >>> int (a &&& 15u)) &&& 0xFFFFu)
    | "v_max_u16" -> Some (fun a b -> max (a &&& 0xFFFFu) (b &&& 0xFFFFu))
    | "v_min_u16" -> Some (fun a b -> min (a &&& 0xFFFFu) (b &&& 0xFFFFu))
    | "v_max_i16" -> Some (fun a b -> uint32 (max (int16 (uint16 a)) (int16 (uint16 b))) &&& 0xFFFFu)
    | "v_min_i16" -> Some (fun a b -> uint32 (min (int16 (uint16 a)) (int16 (uint16 b))) &&& 0xFFFFu)
    | _ -> None

/// Ternary 32-bit ops.
let private alu3 (n: string) : (uint32 -> uint32 -> uint32 -> uint32) option =
    match n with
    | "v_mad_u32_u24" -> Some (fun a b c -> (a &&& 0xFFFFFFu) * (b &&& 0xFFFFFFu) + c)
    | "v_mad_i32_i24" -> Some (fun a b c -> uint32 (((int a <<< 8) >>> 8) * ((int b <<< 8) >>> 8)) + c)
    | "v_mad_f32" | "v_mad_legacy_f32" -> Some (fun a b c -> u32 (f32 a * f32 b + f32 c))
    | "v_fma_f32" -> Some (fun a b c -> u32 (MathF.FusedMultiplyAdd(f32 a, f32 b, f32 c)))
    | "v_bfe_u32" -> Some (fun a b c -> bfe a b c false)
    | "v_bfe_i32" -> Some (fun a b c -> bfe a b c true)
    | "v_bfi_b32" -> Some (fun a b c -> (a &&& b) ||| (~~~a &&& c))
    | "v_alignbit_b32" -> Some (fun a b c -> uint32 (((uint64 a <<< 32) ||| uint64 b) >>> int (c &&& 31u)))
    | "v_alignbyte_b32" -> Some (fun a b c -> uint32 (((uint64 a <<< 32) ||| uint64 b) >>> (8 * int (c &&& 3u))))
    | "v_min3_i32" -> Some (fun a b c -> uint32 (min (int a) (min (int b) (int c))))
    | "v_max3_i32" -> Some (fun a b c -> uint32 (max (int a) (max (int b) (int c))))
    | "v_min3_u32" -> Some (fun a b c -> min a (min b c))
    | "v_max3_u32" -> Some (fun a b c -> max a (max b c))
    | "v_med3_i32" -> Some (fun a b c -> let a, b, c = int a, int b, int c in uint32 (max (min a b) (min (max a b) c)))
    | "v_med3_u32" -> Some (fun a b c -> max (min a b) (min (max a b) c))
    | "v_min3_f32" -> Some (fun a b c -> u32 (fmin (f32 a) (fmin (f32 b) (f32 c))))
    | "v_max3_f32" -> Some (fun a b c -> u32 (fmax (f32 a) (fmax (f32 b) (f32 c))))
    | "v_med3_f32" -> Some (fun a b c -> let a, b, c = f32 a, f32 b, f32 c in u32 (fmax (fmin a b) (fmin (fmax a b) c)))
    | "v_lshl_add_u32" -> Some (fun a b c -> (a <<< int (b &&& 31u)) + c)
    | "v_add_lshl_u32" -> Some (fun a b c -> (a + b) <<< int (c &&& 31u))
    | "v_add3_u32" -> Some (fun a b c -> a + b + c)
    | "v_lshl_or_b32" -> Some (fun a b c -> (a <<< int (b &&& 31u)) ||| c)
    | "v_and_or_b32" -> Some (fun a b c -> (a &&& b) ||| c)
    | "v_or3_b32" -> Some (fun a b c -> a ||| b ||| c)
    | "v_xad_u32" -> Some (fun a b c -> (a ^^^ b) + c)
    | "v_sad_u32" -> Some (fun a b c -> (if a > b then a - b else b - a) + c)
    | "v_sad_u8" ->
        Some (fun a b c ->
            let mutable s = c
            for k in 0 .. 3 do
                let x = (a >>> (8 * k)) &&& 255u
                let y = (b >>> (8 * k)) &&& 255u
                s <- s + (if x > y then x - y else y - x)
            s)
    | "v_perm_b32" ->
        Some (fun a b sel ->
            // bytes: {b, a} as an 8-byte array (b = bytes 0..3, a = 4..7)
            let pick (s: uint32) =
                let s = int (s &&& 0xFFu)
                if s < 8 then
                    let src = if s < 4 then b else a
                    (src >>> (8 * (s &&& 3))) &&& 0xFFu
                elif s = 8 then (if b &&& 0x8000u <> 0u then 0xFFu else 0u)
                elif s = 9 then (if b &&& 0x80000000u <> 0u then 0xFFu else 0u)
                elif s = 10 then (if a &&& 0x8000u <> 0u then 0xFFu else 0u)
                elif s = 11 then (if a &&& 0x80000000u <> 0u then 0xFFu else 0u)
                elif s = 12 then 0u
                else 0xFFu
            pick sel ||| (pick (sel >>> 8) <<< 8) ||| (pick (sel >>> 16) <<< 16) ||| (pick (sel >>> 24) <<< 24))
    | "v_cvt_pk_u8_f32" ->
        Some (fun a b c ->
            let byteIdx = int (b &&& 3u)
            let v = cvtU32 (MathF.Round(f32 a, MidpointRounding.ToEven)) |> min 255u
            (c &&& ~~~(0xFFu <<< (8 * byteIdx))) ||| (v <<< (8 * byteIdx)))
    | _ -> None

let private alu1 (n: string) : (uint32 -> uint32) option =
    match n with
    | "v_mov_b32" -> Some id
    | "v_not_b32" -> Some (~~~)
    | "v_bfrev_b32" -> Some (fun a -> let mutable r = 0u in (for k in 0 .. 31 do if a &&& (1u <<< k) <> 0u then r <- r ||| (1u <<< (31 - k))); r)
    | "v_ffbh_u32" -> Some (fun a -> if a = 0u then 0xFFFFFFFFu else uint32 (Numerics.BitOperations.LeadingZeroCount a))
    | "v_ffbl_b32" -> Some (fun a -> if a = 0u then 0xFFFFFFFFu else uint32 (Numerics.BitOperations.TrailingZeroCount a))
    | "v_ffbh_i32" ->
        Some (fun a ->
            let x = if int a < 0 then ~~~a else a
            if a = 0u || a = 0xFFFFFFFFu then 0xFFFFFFFFu else uint32 (Numerics.BitOperations.LeadingZeroCount x))
    | "v_cvt_f32_i32" -> Some (fun a -> u32 (float32 (int a)))
    | "v_cvt_f32_u32" -> Some (fun a -> u32 (float32 a))
    | "v_cvt_u32_f32" -> Some (fun a -> cvtU32 (f32 a))
    | "v_cvt_i32_f32" -> Some (fun a -> cvtI32 (f32 a))
    | "v_cvt_rpi_i32_f32" -> Some (fun a -> cvtI32 (MathF.Floor(f32 a + 0.5f)))
    | "v_cvt_flr_i32_f32" -> Some (fun a -> cvtI32 (MathF.Floor(f32 a)))
    | "v_cvt_f32_ubyte0" -> Some (fun a -> u32 (float32 (a &&& 255u)))
    | "v_cvt_f32_ubyte1" -> Some (fun a -> u32 (float32 ((a >>> 8) &&& 255u)))
    | "v_cvt_f32_ubyte2" -> Some (fun a -> u32 (float32 ((a >>> 16) &&& 255u)))
    | "v_cvt_f32_ubyte3" -> Some (fun a -> u32 (float32 (a >>> 24)))
    | "v_cvt_f16_f32" -> Some (fun a -> uint32 (BitConverter.HalfToUInt16Bits(Half.op_Explicit (f32 a))))
    | "v_cvt_f32_f16" -> Some (fun a -> u32 (float32 (BitConverter.UInt16BitsToHalf(uint16 a))))
    | "v_rcp_f32" | "v_rcp_iflag_f32" -> Some (fun a -> u32 (1.0f / f32 a))
    | "v_rsq_f32" -> Some (fun a -> u32 (1.0f / MathF.Sqrt(f32 a)))
    | "v_sqrt_f32" -> Some (fun a -> u32 (MathF.Sqrt(f32 a)))
    | "v_floor_f32" -> Some (fun a -> u32 (MathF.Floor(f32 a)))
    | "v_ceil_f32" -> Some (fun a -> u32 (MathF.Ceiling(f32 a)))
    | "v_trunc_f32" -> Some (fun a -> u32 (MathF.Truncate(f32 a)))
    | "v_rndne_f32" -> Some (fun a -> u32 (MathF.Round(f32 a, MidpointRounding.ToEven)))
    | "v_fract_f32" -> Some (fun a -> let x = f32 a in u32 (min (x - MathF.Floor x) 0.99999994f))
    | "v_exp_f32" -> Some (fun a -> u32 (MathF.Pow(2.0f, f32 a)))
    | "v_log_f32" -> Some (fun a -> u32 (MathF.Log2(f32 a)))
    | "v_sin_f32" -> Some (fun a -> u32 (MathF.Sin(f32 a * 2.0f * MathF.PI)))
    | "v_cos_f32" -> Some (fun a -> u32 (MathF.Cos(f32 a * 2.0f * MathF.PI)))
    | _ -> None

/// Compare predicate on 32-bit values.
let private cmp32 (n: string) : (uint32 -> uint32 -> bool) option =
    // v_cmp_<op>_<ty>, v_cmpx_<op>_<ty>, s_cmp_<op>_<ty>
    let parts = n.Split '_'
    if parts.Length < 4 then None else
    let op = parts.[2]
    let ty = parts.[3]
    let si (f: int -> int -> bool) = Some (fun (a: uint32) (b: uint32) -> f (int a) (int b))
    let ui (f: uint32 -> uint32 -> bool) = Some f
    let fl (f: float32 -> float32 -> bool) = Some (fun a b -> f (f32 a) (f32 b))
    match ty with
    | "i32" ->
        match op with
        | "f" -> si (fun _ _ -> false) | "lt" -> si (<) | "eq" -> si (=) | "le" -> si (<=)
        | "gt" -> si (>) | "ne" | "lg" -> si (<>) | "ge" -> si (>=) | "t" -> si (fun _ _ -> true) | _ -> None
    | "u32" ->
        match op with
        | "f" -> ui (fun _ _ -> false) | "lt" -> ui (<) | "eq" -> ui (=) | "le" -> ui (<=)
        | "gt" -> ui (>) | "ne" | "lg" -> ui (<>) | "ge" -> ui (>=) | "t" -> ui (fun _ _ -> true) | _ -> None
    | "f32" ->
        let o a b = not (Single.IsNaN a) && not (Single.IsNaN b)
        match op with
        | "f" -> fl (fun _ _ -> false) | "lt" -> fl (<) | "eq" -> fl (=) | "le" -> fl (<=)
        | "gt" -> fl (>) | "lg" -> fl (fun a b -> o a b && a <> b) | "ge" -> fl (>=)
        | "o" -> fl o | "u" -> fl (fun a b -> not (o a b))
        | "nge" -> fl (fun a b -> not (a >= b)) | "nlg" -> fl (fun a b -> not (o a b && a <> b))
        | "ngt" -> fl (fun a b -> not (a > b)) | "nle" -> fl (fun a b -> not (a <= b))
        | "neq" -> fl (fun a b -> not (a = b)) | "nlt" -> fl (fun a b -> not (a < b))
        | "tru" -> fl (fun _ _ -> true) | _ -> None
    | _ -> None

let private cmp64 (n: string) : (uint64 -> uint64 -> bool) option =
    let parts = n.Split '_'
    if parts.Length < 4 then None else
    let op = parts.[2]
    match parts.[3] with
    | "i64" ->
        let si (f: int64 -> int64 -> bool) = Some (fun (a: uint64) (b: uint64) -> f (int64 a) (int64 b))
        match op with
        | "f" -> si (fun _ _ -> false) | "lt" -> si (<) | "eq" -> si (=) | "le" -> si (<=)
        | "gt" -> si (>) | "ne" | "lg" -> si (<>) | "ge" -> si (>=) | "t" -> si (fun _ _ -> true) | _ -> None
    | "u64" ->
        match op with
        | "f" -> Some (fun _ _ -> false) | "lt" -> Some (<) | "eq" -> Some (=) | "le" -> Some (<=)
        | "gt" -> Some (>) | "ne" | "lg" -> Some (<>) | "ge" -> Some (>=) | "t" -> Some (fun _ _ -> true) | _ -> None
    | _ -> None

// --- SDWA -------------------------------------------------------------------

let private sdwaSrc (sel: int) (sext: bool) (v: uint32) : uint32 =
    match sel with
    | 0 | 1 | 2 | 3 ->
        let b = (v >>> (8 * sel)) &&& 0xFFu
        if sext then uint32 (int (sbyte (byte b))) else b
    | 4 | 5 ->
        let h = (v >>> (16 * (sel - 4))) &&& 0xFFFFu
        if sext then uint32 (int (int16 (uint16 h))) else h
    | _ -> v

let private sdwaDst (sel: int) (unused: int) (old: uint32) (r: uint32) : uint32 =
    let place (shift: int) (width: int) =
        let mask = (if width = 32 then 0xFFFFFFFFu else (1u <<< width) - 1u) <<< shift
        let v = (r <<< shift) &&& mask
        match unused with
        | 2 -> (old &&& ~~~mask) ||| v                     // UNUSED_PRESERVE
        | 1 ->                                                // UNUSED_SEXT
            let top = shift + width
            if top >= 32 then v
            else
                let signBit = (v >>> (top - 1)) &&& 1u
                if signBit = 1u then v ||| (0xFFFFFFFFu <<< top) else v
        | _ -> v                                              // UNUSED_PAD
    match sel with
    | 0 | 1 | 2 | 3 -> place (8 * sel) 8
    | 4 | 5 -> place (16 * (sel - 4)) 16
    | _ -> r

// --- the compiler: Inst -> closure --------------------------------------------

let private ldsAddrCheck (w: Wave) (a: int) (n: int) =
    a >= 0 && a + n <= w.Lds.Length

/// Compile one instruction into a closure over the wave.
let compile (c: Ctx) (inst: Inst) : Compiled =
    let f = fields inst
    let mn = inst.Mnemonic
    let n = baseName mn
    let size = uint64 inst.Size
    let lit = match f.Lit with Some l -> l | None -> 0u
    let k = inst.Kind
    let next (w: Wave) = w.Pc <- w.Pc + size
    let isFloat = isFloatName n
    let g = inst.Info.Gen
    let unimpl () : Compiled = raise (Unimplemented mn)
    // ---------------------------------------------------------------- scalar
    match k with
    | Kind.SOPP ->
        let s16 = int16 (uint16 f.Simm16)
        let branch (cond: Wave -> bool) : Compiled =
            fun w ->
                if cond w then w.Pc <- uint64 (int64 w.Pc + 4L + 4L * int64 s16)
                else next w
        match n with
        | "s_nop" | "s_waitcnt" | "s_setprio" | "s_sleep" | "s_icache_inv" | "s_ttracedata"
        | "s_set_gpr_idx_off" | "s_incperflevel" | "s_decperflevel" | "s_setkill" -> next
        | "s_endpgm" -> fun w -> w.Done <- true
        | "s_branch" -> branch (fun _ -> true)
        | "s_cbranch_scc0" -> branch (fun w -> not w.Scc)
        | "s_cbranch_scc1" -> branch (fun w -> w.Scc)
        | "s_cbranch_vccz" -> branch (fun w -> w.Vcc = 0UL)
        | "s_cbranch_vccnz" -> branch (fun w -> w.Vcc <> 0UL)
        | "s_cbranch_execz" -> branch (fun w -> w.Exec = 0UL)
        | "s_cbranch_execnz" -> branch (fun w -> w.Exec <> 0UL)
        | "s_barrier" -> fun w -> w.AtBarrier <- true; next w
        | "s_sendmsg" -> next  // dealloc / no-op messages for compute
        | _ -> unimpl ()
    | Kind.SOPK ->
        let simm = int (int16 (uint16 f.Simm16))
        let d = f.Sdst
        match n with
        | "s_movk_i32" -> fun w -> writeS32 w d (uint32 simm); next w
        | "s_cmovk_i32" -> fun w -> (if w.Scc then writeS32 w d (uint32 simm)); next w
        | "s_addk_i32" ->
            fun w ->
                let a = int w.Sgpr.[d]
                let r = a + simm
                w.Scc <- ((a >= 0) = (simm >= 0)) && ((r >= 0) <> (a >= 0))
                writeS32 w d (uint32 r); next w
        | "s_mulk_i32" -> fun w -> writeS32 w d (uint32 (int w.Sgpr.[d] * simm)); next w
        | _ when n.StartsWith "s_cmpk_" ->
            let unsigned = n.EndsWith "_u32"
            let rhs = if unsigned then uint32 (uint16 f.Simm16) else uint32 simm
            match cmp32 (n.Replace("s_cmpk_", "s_cmp_")) with
            | Some p -> fun w -> w.Scc <- p w.Sgpr.[d] rhs; next w
            | None -> unimpl ()
        | _ -> unimpl ()
    | Kind.SOP1 ->
        let d = f.Sdst
        let s0 = f.Src0
        let r32 (w: Wave) = src32 c w lit s0 0
        let r64 (w: Wave) = src64 c w lit false s0 0
        let saveexec (op: uint64 -> uint64 -> uint64) : Compiled =
            fun w ->
                let old = w.Exec
                let e = op (r64 w) old
                writeS64 w d old
                w.Exec <- e
                w.Scc <- e <> 0UL
                next w
        match n with
        | "s_mov_b32" -> fun w -> writeS32 w d (r32 w); next w
        | "s_mov_b64" -> fun w -> writeS64 w d (r64 w); next w
        | "s_cmov_b32" -> fun w -> (if w.Scc then writeS32 w d (r32 w)); next w
        | "s_cmov_b64" -> fun w -> (if w.Scc then writeS64 w d (r64 w)); next w
        | "s_not_b32" -> fun w -> let r = ~~~(r32 w) in writeS32 w d r; w.Scc <- r <> 0u; next w
        | "s_not_b64" -> fun w -> let r = ~~~(r64 w) in writeS64 w d r; w.Scc <- r <> 0UL; next w
        | "s_brev_b32" -> fun w -> writeS32 w d ((alu1 "v_bfrev_b32").Value (r32 w)); next w
        | "s_bcnt1_i32_b32" -> fun w -> let r = uint32 (Numerics.BitOperations.PopCount (r32 w)) in writeS32 w d r; w.Scc <- r <> 0u; next w
        | "s_bcnt1_i32_b64" -> fun w -> let r = uint32 (popcnt (r64 w)) in writeS32 w d r; w.Scc <- r <> 0u; next w
        | "s_ff1_i32_b32" -> fun w -> writeS32 w d ((alu1 "v_ffbl_b32").Value (r32 w)); next w
        | "s_ff1_i32_b64" -> fun w -> let v = r64 w in writeS32 w d (if v = 0UL then 0xFFFFFFFFu else uint32 (Numerics.BitOperations.TrailingZeroCount v)); next w
        | "s_flbit_i32_b32" -> fun w -> writeS32 w d ((alu1 "v_ffbh_u32").Value (r32 w)); next w
        | "s_sext_i32_i8" -> fun w -> writeS32 w d (uint32 (int (sbyte (byte (r32 w))))); next w
        | "s_sext_i32_i16" -> fun w -> writeS32 w d (uint32 (int (int16 (uint16 (r32 w))))); next w
        | "s_abs_i32" -> fun w -> let r = uint32 (abs (int (r32 w))) in writeS32 w d r; w.Scc <- r <> 0u; next w
        | "s_and_saveexec_b64" -> saveexec (fun s e -> s &&& e)
        | "s_or_saveexec_b64" -> saveexec (fun s e -> s ||| e)
        | "s_xor_saveexec_b64" -> saveexec (fun s e -> s ^^^ e)
        | "s_andn2_saveexec_b64" -> saveexec (fun s e -> s &&& ~~~e)
        | "s_orn2_saveexec_b64" -> saveexec (fun s e -> s ||| ~~~e)
        | "s_nand_saveexec_b64" -> saveexec (fun s e -> ~~~(s &&& e))
        | "s_nor_saveexec_b64" -> saveexec (fun s e -> ~~~(s ||| e))
        | "s_xnor_saveexec_b64" -> saveexec (fun s e -> ~~~(s ^^^ e))
        | "s_andn1_saveexec_b64" -> saveexec (fun s e -> ~~~s &&& e)
        | "s_orn1_saveexec_b64" -> saveexec (fun s e -> ~~~s ||| e)
        | "s_getpc_b64" -> fun w -> writeS64 w d (w.Pc + 4UL); next w
        | "s_setpc_b64" -> fun w -> w.Pc <- r64 w
        | "s_swappc_b64" -> fun w -> let t = r64 w in writeS64 w d (w.Pc + 4UL); w.Pc <- t
        | "s_bitset0_b32" -> fun w -> writeS32 w d (w.Sgpr.[d] &&& ~~~(1u <<< int (r32 w &&& 31u))); next w
        | "s_bitset1_b32" -> fun w -> writeS32 w d (w.Sgpr.[d] ||| (1u <<< int (r32 w &&& 31u))); next w
        | _ -> unimpl ()
    | Kind.SOP2 ->
        let d = f.Sdst
        let a (w: Wave) = src32 c w lit f.Src0 0
        let b (w: Wave) = src32 c w lit f.Src1 0
        let a64 (w: Wave) = src64 c w lit false f.Src0 0
        let b64 (w: Wave) = src64 c w lit false f.Src1 0
        let logic32 (op: uint32 -> uint32 -> uint32) : Compiled =
            fun w -> let r = op (a w) (b w) in writeS32 w d r; w.Scc <- r <> 0u; next w
        let logic64 (op: uint64 -> uint64 -> uint64) : Compiled =
            fun w -> let r = op (a64 w) (b64 w) in writeS64 w d r; w.Scc <- r <> 0UL; next w
        match n with
        | "s_add_u32" -> fun w -> let r = uint64 (a w) + uint64 (b w) in writeS32 w d (uint32 r); w.Scc <- r > 0xFFFFFFFFUL; next w
        | "s_sub_u32" -> fun w -> let x, y = a w, b w in writeS32 w d (x - y); w.Scc <- y > x; next w
        | "s_addc_u32" -> fun w -> let r = uint64 (a w) + uint64 (b w) + (if w.Scc then 1UL else 0UL) in writeS32 w d (uint32 r); w.Scc <- r > 0xFFFFFFFFUL; next w
        | "s_subb_u32" -> fun w -> let x, y = uint64 (a w), uint64 (b w) + (if w.Scc then 1UL else 0UL) in writeS32 w d (uint32 (x - y)); w.Scc <- y > x; next w
        | "s_add_i32" ->
            fun w ->
                let x, y = int (a w), int (b w)
                let r = x + y
                w.Scc <- ((x >= 0) = (y >= 0)) && ((r >= 0) <> (x >= 0))
                writeS32 w d (uint32 r); next w
        | "s_sub_i32" ->
            fun w ->
                let x, y = int (a w), int (b w)
                let r = x - y
                w.Scc <- ((x >= 0) <> (y >= 0)) && ((r >= 0) <> (x >= 0))
                writeS32 w d (uint32 r); next w
        | "s_min_i32" -> fun w -> let x, y = int (a w), int (b w) in writeS32 w d (uint32 (min x y)); w.Scc <- x < y; next w
        | "s_max_i32" -> fun w -> let x, y = int (a w), int (b w) in writeS32 w d (uint32 (max x y)); w.Scc <- x > y; next w
        | "s_min_u32" -> fun w -> let x, y = a w, b w in writeS32 w d (min x y); w.Scc <- x < y; next w
        | "s_max_u32" -> fun w -> let x, y = a w, b w in writeS32 w d (max x y); w.Scc <- x > y; next w
        | "s_cselect_b32" -> fun w -> writeS32 w d (if w.Scc then a w else b w); next w
        | "s_cselect_b64" -> fun w -> writeS64 w d (if w.Scc then a64 w else b64 w); next w
        | "s_and_b32" -> logic32 (&&&) | "s_or_b32" -> logic32 (|||) | "s_xor_b32" -> logic32 (^^^)
        | "s_andn2_b32" -> logic32 (fun x y -> x &&& ~~~y) | "s_orn2_b32" -> logic32 (fun x y -> x ||| ~~~y)
        | "s_nand_b32" -> logic32 (fun x y -> ~~~(x &&& y)) | "s_nor_b32" -> logic32 (fun x y -> ~~~(x ||| y))
        | "s_xnor_b32" -> logic32 (fun x y -> ~~~(x ^^^ y))
        | "s_and_b64" -> logic64 (&&&) | "s_or_b64" -> logic64 (|||) | "s_xor_b64" -> logic64 (^^^)
        | "s_andn2_b64" -> logic64 (fun x y -> x &&& ~~~y) | "s_orn2_b64" -> logic64 (fun x y -> x ||| ~~~y)
        | "s_nand_b64" -> logic64 (fun x y -> ~~~(x &&& y)) | "s_nor_b64" -> logic64 (fun x y -> ~~~(x ||| y))
        | "s_xnor_b64" -> logic64 (fun x y -> ~~~(x ^^^ y))
        | "s_lshl_b32" -> logic32 (fun x y -> x <<< int (y &&& 31u))
        | "s_lshr_b32" -> logic32 (fun x y -> x >>> int (y &&& 31u))
        | "s_ashr_i32" -> logic32 (fun x y -> uint32 (int x >>> int (y &&& 31u)))
        | "s_lshl_b64" -> fun w -> let r = a64 w <<< int (b w &&& 63u) in writeS64 w d r; w.Scc <- r <> 0UL; next w
        | "s_lshr_b64" -> fun w -> let r = a64 w >>> int (b w &&& 63u) in writeS64 w d r; w.Scc <- r <> 0UL; next w
        | "s_ashr_i64" -> fun w -> let r = uint64 (int64 (a64 w) >>> int (b w &&& 63u)) in writeS64 w d r; w.Scc <- r <> 0UL; next w
        | "s_bfm_b32" -> fun w -> writeS32 w d (((1u <<< int (a w &&& 31u)) - 1u) <<< int (b w &&& 31u)); next w
        | "s_mul_i32" -> fun w -> writeS32 w d (a w * b w); next w
        | "s_mul_hi_u32" -> fun w -> writeS32 w d (uint32 ((uint64 (a w) * uint64 (b w)) >>> 32)); next w
        | "s_mul_hi_i32" -> fun w -> writeS32 w d (uint32 ((int64 (int (a w)) * int64 (int (b w))) >>> 32)); next w
        | "s_bfe_u32" -> fun w -> let y = b w in let r = bfe (a w) (y &&& 31u) ((y >>> 16) &&& 0x7Fu) false in writeS32 w d r; w.Scc <- r <> 0u; next w
        | "s_bfe_i32" -> fun w -> let y = b w in let r = bfe (a w) (y &&& 31u) ((y >>> 16) &&& 0x7Fu) true in writeS32 w d r; w.Scc <- r <> 0u; next w
        | "s_absdiff_i32" -> fun w -> let r = uint32 (abs (int (a w) - int (b w))) in writeS32 w d r; w.Scc <- r <> 0u; next w
        | "s_lshl1_add_u32" | "s_lshl2_add_u32" | "s_lshl3_add_u32" | "s_lshl4_add_u32" ->
            let sh = int n.[6] - int '0'
            fun w -> let r = (uint64 (a w) <<< sh) + uint64 (b w) in writeS32 w d (uint32 r); w.Scc <- r > 0xFFFFFFFFUL; next w
        | "s_pack_ll_b32_b16" -> fun w -> writeS32 w d ((a w &&& 0xFFFFu) ||| (b w <<< 16)); next w
        | "s_pack_lh_b32_b16" -> fun w -> writeS32 w d ((a w &&& 0xFFFFu) ||| (b w &&& 0xFFFF0000u)); next w
        | "s_pack_hh_b32_b16" -> fun w -> writeS32 w d ((a w >>> 16) ||| (b w &&& 0xFFFF0000u)); next w
        | _ -> unimpl ()
    | Kind.SOPC ->
        let a (w: Wave) = src32 c w lit f.Src0 0
        let b (w: Wave) = src32 c w lit f.Src1 0
        match n with
        | "s_cmp_eq_u64" -> fun w -> w.Scc <- src64 c w lit false f.Src0 0 = src64 c w lit false f.Src1 0; next w
        | "s_cmp_lg_u64" -> fun w -> w.Scc <- src64 c w lit false f.Src0 0 <> src64 c w lit false f.Src1 0; next w
        | "s_bitcmp0_b32" -> fun w -> w.Scc <- (a w >>> int (b w &&& 31u)) &&& 1u = 0u; next w
        | "s_bitcmp1_b32" -> fun w -> w.Scc <- (a w >>> int (b w &&& 31u)) &&& 1u = 1u; next w
        | _ ->
            match cmp32 n with
            | Some p -> fun w -> w.Scc <- p (a w) (b w); next w
            | None -> unimpl ()
    | Kind.SMEM ->
        let sbase = f.Src0 * 2
        let d = f.Sdst
        let offset (w: Wave) : uint64 =
            if g = Gen.Gfx9 then
                let imm = if f.Imm = 1 then uint64 (int64 ((f.Offset <<< 11) >>> 11)) else 0UL
                let soff = if f.Soe = 1 then uint64 w.Sgpr.[f.Soffset] elif f.Imm = 0 then uint64 w.Sgpr.[f.Offset &&& 0x7F] else 0UL
                imm + soff
            else
                if f.Imm = 1 then uint64 f.Offset else uint64 w.Sgpr.[f.Offset &&& 0x7F]
        let count =
            if n.EndsWith "x16" then 16 elif n.EndsWith "x8" then 8 elif n.EndsWith "x4" then 4
            elif n.EndsWith "x2" then 2 else 1
        if n.StartsWith "s_load_dword" then
            fun w ->
                let basev = (uint64 w.Sgpr.[sbase] ||| (uint64 (w.Sgpr.[sbase + 1] &&& 0xFFFFu) <<< 32))
                let addr = (basev + offset w) &&& ~~~3UL
                for j in 0 .. count - 1 do
                    writeS32 w (d + j) (rd32 c.Mem (addr + uint64 (4 * j)))
                next w
        elif n.StartsWith "s_buffer_load_dword" then
            fun w ->
                let s = sbase * 2 / 2
                let basev = uint64 w.Sgpr.[s] ||| (uint64 (w.Sgpr.[s + 1] &&& 0xFFFFu) <<< 32)
                let numRecords = w.Sgpr.[s + 2]
                let off = offset w &&& ~~~3UL
                for j in 0 .. count - 1 do
                    let o = off + uint64 (4 * j)
                    let v = if o < uint64 numRecords then rd32 c.Mem (basev + o) else 0u
                    writeS32 w (d + j) v
                next w
        else
            match n with
            | "s_dcache_wb" | "s_dcache_inv" | "s_dcache_wb_vol" | "s_dcache_inv_vol" -> next
            | "s_memtime" | "s_memrealtime" -> fun w -> writeS64 w d 0UL; next w
            | _ -> unimpl ()
    // ---------------------------------------------------------------- vector
    | _ ->
    let vdstV = f.Vdst
    // source selectors and modifiers per encoding
    let isSdwa = k = Kind.VOP1_SDWA || k = Kind.VOP2_SDWA || k = Kind.VOPC_SDWA
    let isDpp = k = Kind.VOP1_DPP || k = Kind.VOP2_DPP
    let isVop3 = k = Kind.VOP3 || k = Kind.VOP3B
    let ext = f.Ext
    let s0sel, s1sel =
        if isSdwa then
            (if g = Gen.Gfx9 && bits ext 23 23 = 1 then bits ext 7 0 else 256 + bits ext 7 0),
            (if g = Gen.Gfx9 && bits ext 31 31 = 1 then f.Vsrc1 else 256 + f.Vsrc1)
        elif isDpp then 256 + bits ext 7 0, 256 + f.Vsrc1
        elif isVop3 then f.Src0, f.Src1
        else f.Src0, 256 + f.Vsrc1
    let s2sel = f.Src2
    if isDpp then raise (Unimplemented (mn + " (DPP)"))
    // float source modifiers (VOP3 abs/neg; SDWA abs/neg/sext)
    let modF (idx: int) (v: uint32) : uint32 =
        if isVop3 && isFloat then
            let v = if (f.Abs >>> idx) &&& 1 = 1 then v &&& 0x7FFFFFFFu else v
            if (f.Neg >>> idx) &&& 1 = 1 then v ^^^ 0x80000000u else v
        elif isSdwa && idx < 2 then
            let selB, sextB, negB, absB = if idx = 0 then 16, 19, 20, 21 else 24, 27, 28, 29
            let v = sdwaSrc (bits ext (selB + 2) selB) (bits ext sextB sextB = 1) v
            if isFloat then
                let v = if bits ext absB absB = 1 then v &&& 0x7FFFFFFFu else v
                if bits ext negB negB = 1 then v ^^^ 0x80000000u else v
            else v
        else v
    let rs0 (w: Wave) lane = modF 0 (src32 c w lit s0sel lane)
    let rs1 (w: Wave) lane = modF 1 (src32 c w lit s1sel lane)
    let rs2 (w: Wave) lane = modF 2 (src32 c w lit s2sel lane)
    // result post-processing: clamp / omod for float ops; SDWA dst select
    let post : uint32 -> uint32 -> uint32 =
        let clampOn, omod =
            if isVop3 then f.Clamp = 1, f.Omod
            elif isSdwa && k <> Kind.VOPC_SDWA then bits ext 13 13 = 1, (if g = Gen.Gfx9 then bits ext 15 14 else 0)
            else false, 0
        let fpost (r: uint32) =
            if not isFloat || n.Contains "_f16" then r else
            let x = f32 r
            let x = match omod with 1 -> x * 2.0f | 2 -> x * 4.0f | 3 -> x * 0.5f | _ -> x
            let x = if clampOn then (if Single.IsNaN x then 0.0f else max 0.0f (min 1.0f x)) else x
            u32 x
        if isSdwa && k <> Kind.VOPC_SDWA then
            let dsel = bits ext 10 8
            let dun = bits ext 12 11
            fun old r -> sdwaDst dsel dun old (fpost r)
        else fun _ r -> fpost r
    let writeV (w: Wave) (lane: int) (r: uint32) =
        let idx = vdstV * 64 + lane
        w.Vgpr.[idx] <- post w.Vgpr.[idx] r
    match k with
    | Kind.VOP1 | Kind.VOP1_SDWA | Kind.VOP1_DPP | Kind.VOP2 | Kind.VOP2_SDWA | Kind.VOP2_DPP | Kind.VOP3 | Kind.VOP3B
        when (match n with
              | "v_nop" | "v_readfirstlane_b32" | "v_readlane_b32" | "v_writelane_b32" | "v_cndmask_b32"
              | "v_mbcnt_lo_u32_b32" | "v_mbcnt_hi_u32_b32" | "v_mac_f32" | "v_madmk_f32" | "v_madak_f32" -> true
              | _ -> n.StartsWith "v_add_co" || n.StartsWith "v_sub_co" || n.StartsWith "v_subrev_co"
                     || n.StartsWith "v_addc_co" || n.StartsWith "v_subb_co" || n.StartsWith "v_subbrev_co"
                     || n = "v_mad_u64_u32" || n = "v_mad_i64_i32" || n.EndsWith "_b64" && (n.StartsWith "v_lsh" || n.StartsWith "v_ashr")) ->
        let carryIn (w: Wave) lane =
            // VOP2 e32 reads VCC; VOP3 e64 reads the SGPR pair in src2
            let m = if isVop3 then src64 c w lit false s2sel 0 else w.Vcc
            (m >>> lane) &&& 1UL
        let sdst = if k = Kind.VOP3B then f.Sdst else 106
        let carryOp (op: Wave -> int -> uint32 -> uint32 -> uint64 * bool) : Compiled =
            fun w ->
                let mask = ref 0UL
                forLanes w (fun lane ->
                    let r, cout = op w lane (rs0 w lane) (rs1 w lane)
                    writeV w lane (uint32 r)
                    if cout then mask.Value <- mask.Value ||| (1UL <<< lane))
                let full = if sdst = 106 then w.Vcc else src64 c w 0u false sdst 0
                let keep = full &&& ~~~w.Exec
                let v = keep ||| mask.Value
                if sdst < 128 then writeS64 w sdst v
                next w
        match n with
        | "v_nop" -> next
        | "v_readfirstlane_b32" ->
            fun w ->
                let e = w.Exec
                let lane = if e = 0UL then 0 else Numerics.BitOperations.TrailingZeroCount e
                writeS32 w vdstV (src32 c w lit s0sel lane); next w
        | "v_readlane_b32" ->
            fun w -> let lane = int (src32 c w lit f.Src1 0 &&& 63u) in writeS32 w vdstV (src32 c w lit f.Src0 lane); next w
        | "v_writelane_b32" ->
            fun w -> let lane = int (src32 c w lit f.Src1 0 &&& 63u) in w.Vgpr.[vdstV * 64 + lane] <- src32 c w lit f.Src0 0; next w
        | "v_cndmask_b32" ->
            fun w ->
                let m = if isVop3 then src64 c w lit false s2sel 0 else w.Vcc
                forLanes w (fun lane -> writeV w lane (if (m >>> lane) &&& 1UL = 1UL then rs1 w lane else rs0 w lane))
                next w
        | "v_mbcnt_lo_u32_b32" ->
            fun w -> forLanes w (fun lane -> writeV w lane (uint32 (popcnt (uint64 (rs0 w lane) &&& ((1UL <<< min lane 32) - 1UL))) + rs1 w lane)); next w
        | "v_mbcnt_hi_u32_b32" ->
            fun w -> forLanes w (fun lane -> writeV w lane (uint32 (if lane <= 32 then 0 else popcnt (uint64 (rs0 w lane) &&& ((1UL <<< (lane - 32)) - 1UL))) + rs1 w lane)); next w
        | "v_mac_f32" ->
            fun w -> forLanes w (fun lane -> writeV w lane (u32 (f32 (rs0 w lane) * f32 (rs1 w lane) + f32 w.Vgpr.[vdstV * 64 + lane]))); next w
        | "v_madmk_f32" ->
            fun w -> forLanes w (fun lane -> writeV w lane (u32 (f32 (rs0 w lane) * f32 lit + f32 (rs1 w lane)))); next w
        | "v_madak_f32" ->
            fun w -> forLanes w (fun lane -> writeV w lane (u32 (f32 (rs0 w lane) * f32 (rs1 w lane) + f32 lit))); next w
        | "v_add_co_u32" -> carryOp (fun _ _ a b -> let r = uint64 a + uint64 b in r, r > 0xFFFFFFFFUL)
        | "v_sub_co_u32" -> carryOp (fun _ _ a b -> uint64 (a - b), b > a)
        | "v_subrev_co_u32" -> carryOp (fun _ _ a b -> uint64 (b - a), a > b)
        | "v_addc_co_u32" -> carryOp (fun w lane a b -> let r = uint64 a + uint64 b + carryIn w lane in r, r > 0xFFFFFFFFUL)
        | "v_subb_co_u32" -> carryOp (fun w lane a b -> let y = uint64 b + carryIn w lane in uint64 (uint32 (uint64 a - y)), y > uint64 a)
        | "v_subbrev_co_u32" -> carryOp (fun w lane a b -> let y = uint64 a + carryIn w lane in uint64 (uint32 (uint64 b - y)), y > uint64 b)
        | "v_mad_u64_u32" | "v_mad_i64_i32" ->
            let signed = n = "v_mad_i64_i32"
            fun w ->
                let mask = ref 0UL
                forLanes w (fun lane ->
                    let a, b = src32 c w lit s0sel lane, src32 c w lit s1sel lane
                    let cc = src64 c w lit false s2sel lane
                    let prod = if signed then uint64 (int64 (int a) * int64 (int b)) else uint64 a * uint64 b
                    let r = prod + cc
                    let carry = if signed then false else r < prod
                    w.Vgpr.[vdstV * 64 + lane] <- uint32 r
                    w.Vgpr.[(vdstV + 1) * 64 + lane] <- uint32 (r >>> 32)
                    if carry then mask.Value <- mask.Value ||| (1UL <<< lane))
                if f.Sdst < 128 then writeS64 w f.Sdst ((src64 c w 0u false f.Sdst 0 &&& ~~~w.Exec) ||| mask.Value)
                next w
        | "v_lshlrev_b64" | "v_lshrrev_b64" | "v_ashrrev_i64" ->
            fun w ->
                forLanes w (fun lane ->
                    let sh = int (src32 c w lit s0sel lane &&& 63u)
                    let v = src64 c w lit false s1sel lane
                    let r =
                        match n with
                        | "v_lshlrev_b64" -> v <<< sh
                        | "v_lshrrev_b64" -> v >>> sh
                        | _ -> uint64 (int64 v >>> sh)
                    w.Vgpr.[vdstV * 64 + lane] <- uint32 r
                    w.Vgpr.[(vdstV + 1) * 64 + lane] <- uint32 (r >>> 32))
                next w
        | _ -> unimpl ()
    | Kind.VOP1 | Kind.VOP1_SDWA | Kind.VOP3 when (alu1 n).IsSome ->
        let op = (alu1 n).Value
        fun w -> forLanes w (fun lane -> writeV w lane (op (rs0 w lane))); next w
    | Kind.VOP2 | Kind.VOP2_SDWA | Kind.VOP3 when (alu2 n).IsSome ->
        let op = (alu2 n).Value
        fun w -> forLanes w (fun lane -> writeV w lane (op (rs0 w lane) (rs1 w lane))); next w
    | Kind.VOP3 when (alu3 n).IsSome ->
        let op = (alu3 n).Value
        fun w -> forLanes w (fun lane -> writeV w lane (op (rs0 w lane) (rs1 w lane) (rs2 w lane))); next w
    | Kind.VOPC | Kind.VOPC_SDWA | Kind.VOP3 when n.StartsWith "v_cmp" ->
        let isX = n.StartsWith "v_cmpx"
        let n2 = if isX then "v_cmp" + n.Substring 6 else n
        let dst =
            if k = Kind.VOP3 then f.Vdst
            elif k = Kind.VOPC_SDWA && g = Gen.Gfx9 && bits ext 15 15 = 1 then bits ext 14 8
            else 106
        let pred : Wave -> int -> bool =
            match cmp32 n2, cmp64 n2 with
            | Some p, _ -> fun w lane -> p (rs0 w lane) (rs1 w lane)
            | None, Some p -> fun w lane -> p (src64 c w lit false s0sel lane) (src64 c w lit false s1sel lane)
            | None, None -> raise (Unimplemented mn)
        fun w ->
            let mask = ref 0UL
            forLanes w (fun lane -> if pred w lane then mask.Value <- mask.Value ||| (1UL <<< lane))
            // inactive lanes write 0
            if dst < 128 then writeS64 w dst mask.Value
            if isX then w.Exec <- mask.Value
            next w
    | Kind.VOP3P -> unimpl ()
    // ---------------------------------------------------------------- LDS
    | Kind.DS ->
        let off = f.Offset0 ||| (f.Offset1 <<< 8)
        let addrV = f.Addr
        let d0 = f.Data0
        let d1 = f.Data1
        let vd = f.Vdst
        let rdLds (w: Wave) (a: int) = if ldsAddrCheck w a 4 then BitConverter.ToUInt32(w.Lds, a) else 0u
        let wrLds (w: Wave) (a: int) (v: uint32) = if ldsAddrCheck w a 4 then BitConverter.TryWriteBytes(Span<byte>(w.Lds, a, 4), v) |> ignore
        let lanesAddr (w: Wave) lane = int (w.Vgpr.[addrV * 64 + lane])
        let m0Limit (w: Wave) = int (min (uint32 w.Lds.Length) (if w.Sgpr.[124] = 0u then uint32 w.Lds.Length else w.Sgpr.[124]))
        ignore m0Limit
        match n with
        | "ds_write_b32" -> fun w -> forLanes w (fun l -> wrLds w (lanesAddr w l + off) w.Vgpr.[d0 * 64 + l]); next w
        | "ds_write_b64" -> fun w -> forLanes w (fun l -> let a = lanesAddr w l + off in wrLds w a w.Vgpr.[d0 * 64 + l]; wrLds w (a + 4) w.Vgpr.[(d0 + 1) * 64 + l]); next w
        | "ds_write_b128" -> fun w -> forLanes w (fun l -> let a = lanesAddr w l + off in for j in 0 .. 3 do wrLds w (a + 4 * j) w.Vgpr.[(d0 + j) * 64 + l]); next w
        | "ds_write2_b32" -> fun w -> forLanes w (fun l -> let a = lanesAddr w l in wrLds w (a + 4 * f.Offset0) w.Vgpr.[d0 * 64 + l]; wrLds w (a + 4 * f.Offset1) w.Vgpr.[d1 * 64 + l]); next w
        | "ds_write2st64_b32" -> fun w -> forLanes w (fun l -> let a = lanesAddr w l in wrLds w (a + 256 * f.Offset0) w.Vgpr.[d0 * 64 + l]; wrLds w (a + 256 * f.Offset1) w.Vgpr.[d1 * 64 + l]); next w
        | "ds_write_b8" -> fun w -> forLanes w (fun l -> let a = lanesAddr w l + off in if ldsAddrCheck w a 1 then w.Lds.[a] <- byte w.Vgpr.[d0 * 64 + l]); next w
        | "ds_write_b16" -> fun w -> forLanes w (fun l -> let a = lanesAddr w l + off in if ldsAddrCheck w a 2 then (w.Lds.[a] <- byte w.Vgpr.[d0 * 64 + l]; w.Lds.[a + 1] <- byte (w.Vgpr.[d0 * 64 + l] >>> 8))); next w
        | "ds_read_b32" -> fun w -> forLanes w (fun l -> w.Vgpr.[vd * 64 + l] <- rdLds w (lanesAddr w l + off)); next w
        | "ds_read_b64" -> fun w -> forLanes w (fun l -> let a = lanesAddr w l + off in w.Vgpr.[vd * 64 + l] <- rdLds w a; w.Vgpr.[(vd + 1) * 64 + l] <- rdLds w (a + 4)); next w
        | "ds_read_b128" -> fun w -> forLanes w (fun l -> let a = lanesAddr w l + off in for j in 0 .. 3 do w.Vgpr.[(vd + j) * 64 + l] <- rdLds w (a + 4 * j)); next w
        | "ds_read2_b32" -> fun w -> forLanes w (fun l -> let a = lanesAddr w l in w.Vgpr.[vd * 64 + l] <- rdLds w (a + 4 * f.Offset0); w.Vgpr.[(vd + 1) * 64 + l] <- rdLds w (a + 4 * f.Offset1)); next w
        | "ds_read2st64_b32" -> fun w -> forLanes w (fun l -> let a = lanesAddr w l in w.Vgpr.[vd * 64 + l] <- rdLds w (a + 256 * f.Offset0); w.Vgpr.[(vd + 1) * 64 + l] <- rdLds w (a + 256 * f.Offset1)); next w
        | "ds_read_u8" -> fun w -> forLanes w (fun l -> let a = lanesAddr w l + off in w.Vgpr.[vd * 64 + l] <- (if ldsAddrCheck w a 1 then uint32 w.Lds.[a] else 0u)); next w
        | "ds_read_i8" -> fun w -> forLanes w (fun l -> let a = lanesAddr w l + off in w.Vgpr.[vd * 64 + l] <- (if ldsAddrCheck w a 1 then uint32 (int (sbyte w.Lds.[a])) else 0u)); next w
        | "ds_read_u16" -> fun w -> forLanes w (fun l -> let a = lanesAddr w l + off in w.Vgpr.[vd * 64 + l] <- (if ldsAddrCheck w a 2 then uint32 (BitConverter.ToUInt16(w.Lds, a)) else 0u)); next w
        | "ds_read_i16" -> fun w -> forLanes w (fun l -> let a = lanesAddr w l + off in w.Vgpr.[vd * 64 + l] <- (if ldsAddrCheck w a 2 then uint32 (int (BitConverter.ToInt16(w.Lds, a))) else 0u)); next w
        | "ds_add_u32" | "ds_add_rtn_u32" | "ds_max_u32" | "ds_min_u32" | "ds_max_i32" | "ds_min_i32" | "ds_and_b32" | "ds_or_b32" | "ds_xor_b32"
        | "ds_max_rtn_u32" | "ds_min_rtn_u32" | "ds_max_rtn_i32" | "ds_min_rtn_i32" | "ds_and_rtn_b32" | "ds_or_rtn_b32" | "ds_xor_rtn_b32"
        | "ds_wrxchg_rtn_b32" | "ds_sub_u32" | "ds_sub_rtn_u32" ->
            let rtn = n.Contains "_rtn_"
            let op : uint32 -> uint32 -> uint32 =
                match n.Replace("_rtn", "") with
                | "ds_add_u32" -> (+) | "ds_sub_u32" -> (-) | "ds_max_u32" -> max | "ds_min_u32" -> min
                | "ds_max_i32" -> (fun a b -> uint32 (max (int a) (int b)))
                | "ds_min_i32" -> (fun a b -> uint32 (min (int a) (int b)))
                | "ds_and_b32" -> (&&&) | "ds_or_b32" -> (|||) | "ds_xor_b32" -> (^^^)
                | _ -> (fun _ b -> b)
            fun w ->
                forLanes w (fun l ->
                    let a = lanesAddr w l + off
                    let old = rdLds w a
                    wrLds w a (op old w.Vgpr.[d0 * 64 + l])
                    if rtn then w.Vgpr.[vd * 64 + l] <- old)
                next w
        | "ds_bpermute_b32" | "ds_permute_b32" ->
            let bper = n = "ds_bpermute_b32"
            fun w ->
                let src = Array.init 64 (fun l -> w.Vgpr.[d0 * 64 + l])
                let addrs = Array.init 64 (fun l -> ((lanesAddr w l + off) >>> 2) &&& 63)
                if bper then
                    forLanes w (fun l -> w.Vgpr.[vd * 64 + l] <- (if (w.Exec >>> addrs.[l]) &&& 1UL = 1UL then src.[addrs.[l]] else 0u))
                else
                    let outv = Array.zeroCreate<uint32> 64
                    forLanes w (fun l -> outv.[addrs.[l]] <- src.[l])
                    forLanes w (fun l -> w.Vgpr.[vd * 64 + l] <- outv.[l])
                next w
        | _ -> unimpl ()
    // ---------------------------------------------------------------- memory
    | Kind.FLAT | Kind.GLOBAL | Kind.GLOBAL_S | Kind.SCRATCH | Kind.SCRATCH_S | Kind.MUBUF ->
        let isBuf = k = Kind.MUBUF
        let isLoad = n.Contains "_load_"
        let isStore = n.Contains "_store_"
        let isAtomic = n.Contains "_atomic_"
        let fmt = n.Substring(n.LastIndexOf '_' + 1)
        let fmtName = if n.Contains "_load_" || n.Contains "_store_" then n.Substring(n.IndexOf(if isLoad then "_load_" else "_store_") + (if isLoad then 6 else 7)) else fmt
        ignore fmt
        let width, signed =
            match fmtName with
            | "ubyte" | "byte" -> 1, false
            | "sbyte" -> 1, true
            | "ushort" | "short" -> 2, false
            | "sshort" -> 2, true
            | "dword" -> 4, false
            | "dwordx2" -> 8, false
            | "dwordx3" -> 12, false
            | "dwordx4" -> 16, false
            | _ -> 0, false
        if not isAtomic && width = 0 then raise (Unimplemented mn)
        let vd = if isBuf then f.Data else f.Vdst   // MUBUF: vdata is both source and destination
        let dataV = f.Data
        let addrV = f.Addr
        // per-lane effective address (VA, or LDS/scratch offset); returns struct(space, addr, inRange count)
        // space: 0 global VA, 1 LDS, 2 scratch VA
        let sharedAp = aperture c true
        let privAp = aperture c false
        let ioff = if g = Gen.Gfx9 && not isBuf then (if k = Kind.FLAT then int64 (f.Offset &&& 0xFFF) else int64 ((f.Offset <<< 19) >>> 19)) else 0L
        let laneAddr (w: Wave) (lane: int) : struct (int * uint64 * int) =
            match k with
            | Kind.MUBUF ->
                let s = f.Srsrc * 4
                let d0, d1, d2, d3 = w.Sgpr.[s], w.Sgpr.[s + 1], w.Sgpr.[s + 2], w.Sgpr.[s + 3]
                ignore d3
                let basev = uint64 d0 ||| (uint64 (d1 &&& 0xFFFFu) <<< 32)
                let stride = int ((d1 >>> 16) &&& 0x3FFFu)
                let numRecords = d2
                let vo = if f.Offen = 1 then (if f.Idxen = 1 then w.Vgpr.[(addrV + 1) * 64 + lane] else w.Vgpr.[addrV * 64 + lane]) else 0u
                let idx = if f.Idxen = 1 then w.Vgpr.[addrV * 64 + lane] else 0u
                let soff = src32 c w 0u f.Soffset lane
                let offset = uint64 vo + uint64 f.Offset
                let a = basev + uint64 soff + offset + uint64 idx * uint64 stride
                // Vega ISA 8.1.5 range checking: raw buffer (idxen=0): (inst_offset + vgpr_offset) >= num_records
                // is out of range, per dword component; structured: index >= num_records.
                let inRange =
                    if f.Idxen = 1 && stride <> 0 then (if uint64 idx < uint64 numRecords then 1000 else 0)
                    else
                        if offset >= uint64 numRecords then 0
                        else int (min 1000UL ((uint64 numRecords - offset + 3UL) / 4UL))
                struct (0, a, inRange)
            | Kind.GLOBAL | Kind.FLAT ->
                let a = uint64 w.Vgpr.[addrV * 64 + lane] ||| (uint64 w.Vgpr.[(addrV + 1) * 64 + lane] <<< 32)
                let a = uint64 (int64 a + ioff)
                if k = Kind.FLAT && sharedAp <> 0UL && ((a >>> 32) &&& 0xFFFF0000UL) = (sharedAp >>> 32) then struct (1, a &&& 0xFFFFFFFFUL, 1000)
                elif k = Kind.FLAT && privAp <> 0UL && ((a >>> 32) &&& 0xFFFF0000UL) = (privAp >>> 32) then
                    struct (2, w.ScratchBase + (a &&& 0xFFFFFFFFUL) * 64UL, 1000)
                else struct (0, a, 1000)
            | Kind.GLOBAL_S ->
                let sb = uint64 w.Sgpr.[f.Saddr] ||| (uint64 w.Sgpr.[f.Saddr + 1] <<< 32)
                struct (0, uint64 (int64 (sb + uint64 w.Vgpr.[addrV * 64 + lane]) + ioff), 1000)
            | _ ->
                // scratch: swizzled per lane (dword interleave); private base = wave scratch
                let o = (if k = Kind.SCRATCH then int64 w.Vgpr.[addrV * 64 + lane] else int64 w.Sgpr.[f.Saddr]) + ioff
                struct (2, uint64 o, 1000)
        let tmp = Array.zeroCreate<byte> 16
        // tmp[0..n) <-> memory (closures cannot take spans)
        let readBytes (w: Wave) (space: int) (a: uint64) (n: int) =
            match space with
            | 1 -> if ldsAddrCheck w (int a) n then Array.blit w.Lds (int a) tmp 0 n else Array.fill tmp 0 n 0uy
            | _ -> c.Mem.Read(a, Span<byte>(tmp, 0, n))
        let writeBytes (w: Wave) (space: int) (a: uint64) (n: int) =
            match space with
            | 1 -> if ldsAddrCheck w (int a) n then Array.blit tmp 0 w.Lds (int a) n
            | _ -> c.Mem.Write(a, ReadOnlySpan<byte>(tmp, 0, n))
        if isLoad then
            fun w ->
                forLanes w (fun lane ->
                    let struct (space, a, inRange) = laneAddr w lane
                    let dwords = max 1 (width / 4)
                    if width < 4 then
                        let v =
                            if inRange > 0 then
                                readBytes w space a width
                                let raw = if width = 1 then uint32 tmp.[0] else uint32 tmp.[0] ||| (uint32 tmp.[1] <<< 8)
                                if signed then (if width = 1 then uint32 (int (sbyte (byte raw))) else uint32 (int (int16 (uint16 raw)))) else raw
                            else 0u
                        w.Vgpr.[vd * 64 + lane] <- v
                    else
                        for j in 0 .. dwords - 1 do
                            let v =
                                if j < inRange then
                                    readBytes w space (a + uint64 (4 * j)) 4
                                    BitConverter.ToUInt32(tmp, 0)
                                else 0u
                            w.Vgpr.[(vd + j) * 64 + lane] <- v)
                next w
        elif isStore then
            let dataReg = if isBuf then dataV else dataV
            fun w ->
                forLanes w (fun lane ->
                    let struct (space, a, inRange) = laneAddr w lane
                    if width < 4 then
                        if inRange > 0 then
                            let v = w.Vgpr.[dataReg * 64 + lane]
                            tmp.[0] <- byte v
                            tmp.[1] <- byte (v >>> 8)
                            writeBytes w space a width
                    else
                        for j in 0 .. width / 4 - 1 do
                            if j < inRange then
                                let v = w.Vgpr.[(dataReg + j) * 64 + lane]
                                BitConverter.TryWriteBytes(Span<byte>(tmp, 0, 4), v) |> ignore
                                writeBytes w space (a + uint64 (4 * j)) 4)
                next w
        else
            // 32-bit atomics: <seg>_atomic_<op>
            let opName = n.Substring(n.IndexOf "_atomic_" + 8)
            let op : (uint32 -> uint32 -> uint32) option =
                match opName with
                | "add" -> Some (+) | "sub" -> Some (-) | "swap" -> Some (fun _ b -> b)
                | "smin" -> Some (fun a b -> uint32 (min (int a) (int b))) | "smax" -> Some (fun a b -> uint32 (max (int a) (int b)))
                | "umin" -> Some min | "umax" -> Some max
                | "and" -> Some (&&&) | "or" -> Some (|||) | "xor" -> Some (^^^)
                | "inc" -> Some (fun a b -> if a >= b then 0u else a + 1u)
                | "dec" -> Some (fun a b -> if a = 0u || a > b then b else a - 1u)
                | _ -> None
            match op with
            | None -> raise (Unimplemented mn)
            | Some op ->
                let rtn = f.Glc = 1
                fun w ->
                    forLanes w (fun lane ->
                        let struct (space, a, inRange) = laneAddr w lane
                        if inRange > 0 then
                            readBytes w space a 4
                            let old = BitConverter.ToUInt32(tmp, 0)
                            let nv = op old w.Vgpr.[dataV * 64 + lane]
                            BitConverter.TryWriteBytes(Span<byte>(tmp, 0, 4), nv) |> ignore
                            writeBytes w space a 4
                            if rtn then w.Vgpr.[(if isBuf then dataV else vd) * 64 + lane] <- old
                        elif rtn then w.Vgpr.[(if isBuf then dataV else vd) * 64 + lane] <- 0u)
                    next w
    | _ -> unimpl ()

// --- program cache + workgroup / dispatch execution ----------------------------

/// Compiled-instruction cache for one dispatch (keyed by PC).
type Program(c: Ctx) =
    let cache = Dictionary<uint64, Compiled * Inst>()
    member _.Fetch(pc: uint64) : Compiled * Inst =
        match cache.TryGetValue pc with
        | true, x -> x
        | _ ->
            let buf = Array.zeroCreate<byte> 12
            // fetch up to 3 dwords; a fault on the tail words is fine if unused
            let ws = Array.zeroCreate<uint32> 3
            let mutable got = 0
            (try
                for j in 0 .. 2 do
                    c.Mem.Read(pc + uint64 (4 * j), Span<byte>(buf, 4 * j, 4))
                    ws.[j] <- BitConverter.ToUInt32(buf, 4 * j)
                    got <- j + 1
             with GpuFault _ when got > 0 -> ())
            let ws = Array.sub ws 0 got
            match tryDecodeOne c.D.Gen ws 0 with
            | Some inst ->
                let x = (compile c inst, inst)
                cache.[pc] <- x
                x
            | None -> raise (Unimplemented ("undecodable word 0x" + ws.[0].ToString("x8") + " at pc 0x" + pc.ToString("x")))

/// One workgroup in flight.
type private Group = {
    Waves: Wave[]
}

/// A running dispatch; Step(budget) runs at most `budget` wave instructions.
type DispatchRun(mem: IGpuMem, d: Dispatch) =
    let c = { Mem = mem; D = d }
    let prog = Program c
    let mutable steps = 0L
    let mutable gx, gy, gz = 0, 0, 0
    let mutable group : Group option = None
    let mutable finished = false
    let mutable result = Running
    let threads = max 1 (d.NumThreadX * d.NumThreadY * d.NumThreadZ)
    let ldsBytes =
        // RSRC2.LDS_SIZE granularity: 128 dwords on gfx9
        let gran = int ((d.Rsrc2 >>> 15) &&& 0x1FFu) * 512
        max gran 0
    let startGroup () =
        let lds = Array.zeroCreate<byte> (max ldsBytes 65536)
        let nWaves = (threads + 63) / 64
        let userSgpr = int ((d.Rsrc2 >>> 1) &&& 0x1Fu)
        let tgx = (d.Rsrc2 >>> 7) &&& 1u = 1u
        let tgy = (d.Rsrc2 >>> 8) &&& 1u = 1u
        let tgz = (d.Rsrc2 >>> 9) &&& 1u = 1u
        let tgSize = (d.Rsrc2 >>> 10) &&& 1u = 1u
        let tidig = int ((d.Rsrc2 >>> 11) &&& 3u)
        let scratchEn = d.Rsrc2 &&& 1u = 1u
        let waves =
            Array.init nWaves (fun wi ->
                let w = Wave lds
                for i in 0 .. userSgpr - 1 do w.Sgpr.[i] <- d.UserData.[i]
                let mutable s = userSgpr
                if tgx then (w.Sgpr.[s] <- uint32 (d.StartX + gx); s <- s + 1)
                if tgy then (w.Sgpr.[s] <- uint32 (d.StartY + gy); s <- s + 1)
                if tgz then (w.Sgpr.[s] <- uint32 (d.StartZ + gz); s <- s + 1)
                if tgSize then
                    // ordered append / workgroup info: wave count in [5:0], first wave bit 6? (gfx9: TG_SIZE = waves in group)
                    w.Sgpr.[s] <- uint32 nWaves; s <- s + 1
                if scratchEn then
                    let waveIndex = ((gz * d.DimY + gy) * d.DimX + gx) * nWaves + wi
                    w.Sgpr.[s] <- uint32 (waveIndex * d.ScratchWaveBytes); s <- s + 1
                    w.ScratchBase <- d.ScratchBase + uint64 (waveIndex * d.ScratchWaveBytes)
                let mutable exec = 0UL
                for lane in 0 .. 63 do
                    let t = wi * 64 + lane
                    if t < threads then
                        exec <- exec ||| (1UL <<< lane)
                        let tx = t % d.NumThreadX
                        let ty = (t / d.NumThreadX) % d.NumThreadY
                        let tz = t / (d.NumThreadX * d.NumThreadY)
                        w.Vgpr.[0 * 64 + lane] <- uint32 tx
                        if tidig >= 1 then w.Vgpr.[1 * 64 + lane] <- uint32 ty
                        if tidig >= 2 then w.Vgpr.[2 * 64 + lane] <- uint32 tz
                w.Exec <- exec
                w.Pc <- d.PgmAddr
                w)
        group <- Some { Waves = waves }
    let advanceGroup () =
        gx <- gx + 1
        if gx >= d.DimX then
            gx <- 0
            gy <- gy + 1
            if gy >= d.DimY then
                gy <- 0
                gz <- gz + 1
        if gz >= d.DimZ then finished <- true
    do if d.DimX <= 0 || d.DimY <= 0 || d.DimZ <= 0 then finished <- true
    member _.Steps = steps
    member _.Result = result
    member _.Ctx = c
    /// Run up to `budget` instructions; returns Running while work remains.
    member this.Step(budget: int64) : StepResult =
        match result with
        | Running ->
            let mutable left = budget
            while left > 0L && result = Running do
                if finished then result <- Completed steps
                else
                    if group.IsNone then startGroup ()
                    let g = group.Value
                    // run each live, non-barrier wave until it ends, hits a barrier, or the budget runs out
                    let mutable progressed = false
                    for w in g.Waves do
                        while left > 0L && not w.Done && not w.AtBarrier && result = Running do
                            let pc = w.Pc
                            try
                                let (run, _) = prog.Fetch pc
                                run w
                                steps <- steps + 1L
                                left <- left - 1L
                                progressed <- true
                            with
                            | GpuFault(va, wr) -> result <- Fault(va, wr, pc)
                            | Unimplemented m -> result <- Hung("unimplemented " + m + " at pc 0x" + pc.ToString("x"))
                    if result = Running then
                        let live = g.Waves |> Array.filter (fun w -> not w.Done)
                        if live.Length = 0 then
                            group <- None
                            advanceGroup ()
                        elif live |> Array.forall (fun w -> w.AtBarrier) then
                            for w in live do w.AtBarrier <- false
                        elif not progressed && left > 0L then
                            result <- Hung "no progress"
            result
        | r -> r

let start (mem: IGpuMem) (d: Dispatch) = DispatchRun(mem, d)

/// Run a dispatch to completion (tests / tools).
let runToEnd (mem: IGpuMem) (d: Dispatch) (maxSteps: int64) : StepResult =
    let r = DispatchRun(mem, d)
    match r.Step maxSteps with
    | Running -> Hung "step limit"
    | x -> x
