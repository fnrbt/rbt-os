/// Gfx12.0 float numerics as documented in the PRM, so code that works on
/// the emulator also works on hardware:
///
///  * Extended math (MATH): results within the documented precision, not
///    exact. Each result is the exact value moved by a deterministic
///    pseudo-random amount inside the documented error bound (seeded by the
///    function and input bits), so code that silently relies on exact math
///    (e.g. sqrt(4) = 2, x * (1/x) = 1, sin(pi) = 0) fails here as it may on
///    hardware. Bounds (DG1 PRM Vol 9 "Math", Xe-LP Gfx12.0):
///      INV 1 ULP; SQRT 1 ULP; RSQ 3 ULP; EXP 3 ULP;
///      LOG |err| <= 2^-21 for x in [0.5, 2], relative 2^-21 elsewhere;
///      SIN/COS |err| <= 0.0008 for |x| <= 32767 pi, periodic beyond with the
///      period of the hardware's internal pi (modelled as float32 pi);
///      FDIV = a * INV(b) (the PRM's "A/B = A * (1/B)");
///      POW = EXP(b * LOG(a)) (no precision requirement; GPGPU half_pow).
///    Special values follow the PRM tables (KBL Vol 7 "Extended Math";
///    denormal inputs count as zero), IEEE or ALT mode (cr0.0[0]).
///  * INT DIV (quotient / remainder): SIMD8 only, no source modifiers,
///    D/UD; divide by zero per the G45 table (the only documented one):
///    signed q = r = 0x7FFFFFFF (n >= 0) or 0x80000000 (n < 0), unsigned
///    q = r = 0xFFFFFFFF. INT_MIN / -1 wraps (q = INT_MIN, r = 0; undocumented).
///  * cr0.0[5:4] rounding (RNE/RU/RD/RTZ) for ADD/MUL/MAD, with the PRM's
///    overflow rule (directed modes round overflow to +/-fmax or +/-inf).
///    MATH supports RNE only.
///  * ALT mode (cr0.0[0] = 1, F only): inputs +/-inf -> +/-fmax, denormals
///    -> 0, NaN -> +0; results +/-inf -> +/-fmax; LOG/SQRT/RSQ of |x|.
module Gpu.Intel.Gen12Math

open System

let FMax = Single.MaxValue

let private bits (f: float32) = BitConverter.SingleToInt32Bits f
let private ofBits (b: int) = BitConverter.Int32BitsToSingle b

let isDenorm (f: float32) = let b = bits f in b &&& 0x7F800000 = 0 && b &&& 0x007FFFFF <> 0
let isSNaN (f: float32) = Single.IsNaN f && (bits f &&& 0x00400000 = 0)
let quiet (f: float32) = ofBits (bits f ||| 0x00400000)

/// Deterministic value in [-1, 1] from the inputs (splitmix64).
let private jitter (func: int) (a: float32) (b: float32) : float =
    let mutable z = (uint64 (uint32 (bits a)) <<< 32) ^^^ uint64 (uint32 (bits b)) ^^^ (uint64 func * 0x9E3779B97F4A7C15UL)
    z <- (z ^^^ (z >>> 30)) * 0xBF58476D1CE4E5B9UL
    z <- (z ^^^ (z >>> 27)) * 0x94D049BB133111EBUL
    z <- z ^^^ (z >>> 31)
    float (z >>> 11) / float (1UL <<< 53) * 2.0 - 1.0

/// A float32 within `bound` of `exact`, offset by a deterministic fraction
/// of the bound (rounded toward `exact` when rounding would leave the bound).
let private withinAbs (func: int) (a: float32) (b: float32) (bound: float) (exact: float) : float32 =
    let f = float32 (exact + jitter func a b * bound)
    if Single.IsInfinity f || abs (float f - exact) <= bound then f
    elif float f > exact then MathF.BitDecrement f
    else MathF.BitIncrement f

/// Within `ulps` ULPs (of the float32 spacing at the exact value).
let private withinUlps (func: int) (a: float32) (b: float32) (ulps: int) (exact: float) : float32 =
    let f = float32 exact
    if ulps = 0 || Single.IsInfinity f || f = 0.0f then f
    else
        let m = abs f
        let ulp = float (MathF.BitIncrement m - m)
        withinAbs func a b (float ulps * ulp) exact

let private sinCos (isCos: bool) (x: float32) (approx: bool) : float32 =
    // within +/- 32767 pi the documented bound holds; beyond, the period
    // is that of the hardware's finite-precision pi (modelled as float32 pi)
    let xd = float x
    let twoPi = if abs xd <= 32767.0 * Math.PI then 2.0 * Math.PI else 2.0 * float (float32 Math.PI)
    let r = xd - twoPi * Math.Round(xd / twoPi)
    let exact = if isCos then Math.Cos r else Math.Sin r
    if not approx then float32 exact
    else
        let v = withinAbs (if isCos then 7 else 6) x 0.0f 0.0008 exact
        max -1.0f (min 1.0f v)

/// One extended-math function on float32 inputs (already denormal-flushed /
/// ALT-mapped by the caller as for any float source). `approx` = false
/// gives correctly rounded results (debugging only).
let rec math (func: int) (a0: float32) (b0: float32) (alt: bool) (approx: bool) : float32 =
    let z (f: float32) = if isDenorm f then (if f < 0.0f then -0.0f else 0.0f) else f
    let a = z a0
    let b = z b0
    let nan = Single.NaN
    let r =
        match func with
        | 1 -> // INV
            if Single.IsNaN a then a
            elif a = 0.0f then (if alt then (if bits a < 0 then -FMax else FMax) elif bits a < 0 then Single.NegativeInfinity else Single.PositiveInfinity)
            elif Single.IsInfinity a then (if a > 0.0f then 0.0f else -0.0f)
            else withinUlps 1 a 0.0f (if approx then 1 else 0) (1.0 / float a)
        | 2 -> // LOG2
            let a = if alt then abs a else a
            if Single.IsNaN a then a
            elif a = 0.0f then (if alt then -FMax else Single.NegativeInfinity)
            elif a < 0.0f then nan
            elif Single.IsPositiveInfinity a then a
            else
                let e = Math.Log2(float a)
                if not approx then float32 e
                elif a >= 0.5f && a <= 2.0f then withinAbs 2 a 0.0f (Math.Pow(2.0, -21.0)) e
                else withinAbs 2 a 0.0f (abs e * Math.Pow(2.0, -21.0)) e
        | 3 -> // EXP2
            if Single.IsNaN a then a
            elif a = 0.0f then 1.0f
            elif Single.IsPositiveInfinity a then a
            elif Single.IsNegativeInfinity a then 0.0f
            else withinUlps 3 a 0.0f (if approx then 3 else 0) (Math.Pow(2.0, float a))
        | 4 -> // SQRT
            let a = if alt then abs a else a
            if Single.IsNaN a then a
            elif a = 0.0f then (if alt then 0.0f else a)       // sqrt(-0) = -0
            elif a < 0.0f then nan
            elif Single.IsPositiveInfinity a then a
            else withinUlps 4 a 0.0f (if approx then 1 else 0) (Math.Sqrt(float a))
        | 5 -> // RSQ
            let a = if alt then abs a else a
            if Single.IsNaN a then a
            elif a = 0.0f then (if alt then FMax elif bits a < 0 then Single.NegativeInfinity else Single.PositiveInfinity)
            elif a < 0.0f then nan
            elif Single.IsPositiveInfinity a then 0.0f
            else withinUlps 5 a 0.0f (if approx then 3 else 0) (1.0 / Math.Sqrt(float a))
        | 6 | 7 ->
            if Single.IsNaN a then a
            elif Single.IsInfinity a then nan
            elif a = 0.0f then (if func = 6 then a else 1.0f)
            else sinCos (func = 7) a approx
        | 9 -> // FDIV = a * (1/b)
            if Single.IsNaN a then a
            elif Single.IsNaN b then b
            else a * math 1 b 0.0f alt approx
        | 10 -> // POW = exp2(b * log2(a))
            if a = 1.0f || b = 0.0f then 1.0f
            elif Single.IsNaN a then a
            elif Single.IsNaN b then b
            elif not approx then MathF.Pow(a, b)
            elif a < 0.0f then
                // integer exponents keep the sign rule of pow
                if MathF.Round b = b then
                    let m = math 10 (-a) b alt approx
                    if (abs (int64 b)) % 2L = 1L then -m else m
                else nan
            else math 3 (b * math 2 a 0.0f alt approx) 0.0f alt approx
        | _ -> failwithf "math function %d" func
    if alt && Single.IsInfinity r then (if r > 0.0f then FMax else -FMax) else r

/// INT DIV (functions 0xC quotient, 0xD remainder) on 32-bit operands.
let intDiv (func: int) (signed: bool) (n: int64) (d: int64) : int64 =
    if signed then
        let n = int64 (int32 n)
        let d = int64 (int32 d)
        if d = 0L then (if n >= 0L then 0x7FFFFFFFL else int64 Int32.MinValue)
        elif n = int64 Int32.MinValue && d = -1L then (if func = 0xD then 0L else int64 Int32.MinValue)
        elif func = 0xD then n % d
        else n / d
    else
        let n = int64 (uint32 n)
        let d = int64 (uint32 d)
        if d = 0L then 0xFFFFFFFFL
        elif func = 0xD then n % d
        else n / d

/// Round the exact value hi + lo (|lo| tiny relative to hi) to float32 with
/// cr0 rounding mode `rm` (0 RNE, 1 RU, 2 RD, 3 RTZ), applying the PRM's
/// overflow rule.
let roundF32 (rm: int) (hi: float) (lo: float) : float32 =
    let f = float32 hi
    if rm = 0 || Double.IsNaN hi then f
    else
        let exactAbove (f: float32) = (hi - float f) + lo > 0.0
        let exactBelow (f: float32) = (hi - float f) + lo < 0.0
        if Single.IsInfinity f && not (Double.IsInfinity hi) then
            // overflow: +: RU -> +inf, RD/RZ -> +fmax; -: RD -> -inf, RU/RZ -> -fmax
            if hi > 0.0 then (if rm = 1 then f else FMax) else (if rm = 2 then f else -FMax)
        elif Single.IsInfinity f then f
        else
            match rm with
            | 1 -> if exactAbove f then MathF.BitIncrement f else f
            | 2 -> if exactBelow f then MathF.BitDecrement f else f
            | _ ->
                if f > 0.0f && exactBelow f then MathF.BitDecrement f
                elif f < 0.0f && exactAbove f then MathF.BitIncrement f
                elif f = 0.0f then (if hi + lo < 0.0 then -0.0f else if hi + lo > 0.0 then 0.0f else f)
                else f

let twoSum (a: float) (b: float) =
    let s = a + b
    let bb = s - a
    let err = (a - (s - bb)) + (b - bb)
    struct (s, err)

/// Round hi + lo to float32, nearest-even (correct when float32 hi is a tie
/// that lo breaks).
let roundPairRne (hi: float) (lo: float) : float32 =
    let f = float32 hi
    if lo = 0.0 || Single.IsInfinity f || Double.IsNaN hi then f
    else
        let d = hi - float f
        let up = MathF.BitIncrement f
        let down = MathF.BitDecrement f
        // exactly halfway between f and a neighbour, and lo breaks the tie
        if d <> 0.0 && abs d = abs (float (if d > 0.0 then up else down) - float f) / 2.0 then
            if (d > 0.0) = (lo > 0.0) then (if d > 0.0 then up else down) else f
        elif d = 0.0 then f
        else f

let add (rm: int) (a: float32) (b: float32) : float32 =
    if rm = 0 then a + b
    elif Single.IsNaN a || Single.IsNaN b || Single.IsInfinity a || Single.IsInfinity b then a + b
    else
        let struct (s, e) = twoSum (float a) (float b)
        if s = 0.0 && e = 0.0 then (if rm = 2 && (bits a < 0 || bits b < 0) then -0.0f elif rm = 2 then 0.0f else a + b)
        else roundF32 rm s e

let mul (rm: int) (a: float32) (b: float32) : float32 =
    if rm = 0 then a * b
    elif Single.IsNaN a || Single.IsNaN b || Single.IsInfinity a || Single.IsInfinity b then a * b
    else roundF32 rm (float a * float b) 0.0

/// a * b + c, fused (single rounding).
let mad (rm: int) (a: float32) (b: float32) (c: float32) : float32 =
    if rm = 0 then MathF.FusedMultiplyAdd(a, b, c)
    elif Single.IsNaN a || Single.IsNaN b || Single.IsNaN c || Single.IsInfinity a || Single.IsInfinity b || Single.IsInfinity c then
        MathF.FusedMultiplyAdd(a, b, c)
    else
        let struct (s, e) = twoSum (float a * float b) (float c)
        if s = 0.0 && e = 0.0 then MathF.FusedMultiplyAdd(a, b, c)
        else roundF32 rm s e

/// ALT-mode source mapping for F: +/-inf -> +/-fmax, denormal -> 0, NaN -> +0.
let altSrc (f: float32) =
    if Single.IsNaN f then 0.0f
    elif Single.IsPositiveInfinity f then FMax
    elif Single.IsNegativeInfinity f then -FMax
    elif isDenorm f then (if f < 0.0f then -0.0f else 0.0f)
    else f

/// ALT-mode result mapping: +/-inf -> +/-fmax.
let altDst (f: float32) =
    if Single.IsPositiveInfinity f then FMax
    elif Single.IsNegativeInfinity f then -FMax
    else f
