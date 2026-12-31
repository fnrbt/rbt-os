/// Pure-F# IEEE-754 double-precision freestanding math routines for AArch64 AOT.
/// Exported as [<NoAllocSysV("arm_libm_*")>] taking/returning IEEE-754 bit patterns
/// in int64 registers (x0/x1 -> x0) and bridged to AAPCS64 d0/d1 -> d0 in virt.S.
/// Zero C, zero host import slots, zero heap allocation.
module ArmLibm

open System

let private toF (bits: int64) : float = BitConverter.Int64BitsToDouble bits
let private toB (x: float) : int64 = BitConverter.DoubleToInt64Bits x

let [<Literal>] private pi = 3.14159265358979323846
let [<Literal>] private twoPi = 6.28318530717958647692
let [<Literal>] private halfPi = 1.57079632679489661923
let [<Literal>] private ln2 = 0.69314718055994530942
let [<Literal>] private invLn2 = 1.44269504088896340736
let [<Literal>] private invLn10 = 0.43429448190325182765

let private absF (x: float) : float = if x < 0.0 then -x else x
let private isNaN (x: float) : bool = x <> x

let private floorF (x: float) : float =
    let bits = toB x
    let exp = int ((uint64 bits >>> 52) &&& 0x7FFUL) - 1023
    if exp >= 52 then x
    elif exp < 0 then
        if x >= 0.0 then 0.0 else -1.0
    else
        let i = int64 x
        let fi = float i
        if fi > x then fi - 1.0 else fi

let private ldexp2 (x: float) (n: int) : float =
    if x = 0.0 || isNaN x then x
    elif n > 1023 then x * 1.0e308 * 1.0e308
    elif n < -1022 then 0.0
    else
        let scaleBits = int64 (n + 1023) <<< 52
        x * toF scaleBits

let private expCore (x: float) : float =
    if isNaN x then x
    elif x > 709.782712893384 then 1.0 / 0.0
    elif x < -745.1332191019412 then 0.0
    else
        let k = int (floorF (x * invLn2 + 0.5))
        let r = x - float k * ln2
        // Degree-11 Horner polynomial for exp(r) on [-ln2/2, ln2/2]
        let p =
            1.0 + r * (1.0 + r * (0.5 + r * (0.16666666666666666
                + r * (0.041666666666666664 + r * (0.008333333333333333
                + r * (0.001388888888888889 + r * (0.0001984126984126984
                + r * (2.48015873015873e-5 + r * (2.7557319223985893e-6
                + r * 2.7557319223985893e-7)))))))))
        if k > 1023 then ldexp2 (ldexp2 p 512) (k - 512)
        elif k < -1022 then ldexp2 (ldexp2 p -512) (k + 512)
        else ldexp2 p k

let private logCore (x: float) : float =
    if isNaN x || x < 0.0 then 0.0 / 0.0
    elif x = 0.0 then -1.0 / 0.0
    else
        let bits = toB x
        let rawExp = int ((uint64 bits >>> 52) &&& 0x7FFUL)
        if rawExp = 0x7FF then x
        else
            let mutable e = rawExp - 1023
            let mutable m = toF ((bits &&& 0x000FFFFFFFFFFFFFL) ||| 0x3FF0000000000000L)
            if m > 1.4142135623730951 then
                m <- m * 0.5
                e <- e + 1
            let t = (m - 1.0) / (m + 1.0)
            let t2 = t * t
            let p =
                2.0 * t * (1.0 + t2 * (0.3333333333333333 + t2 * (0.2
                    + t2 * (0.14285714285714285 + t2 * (0.1111111111111111
                    + t2 * (0.09090909090909091 + t2 * (0.07692307692307693
                    + t2 * 0.06666666666666667)))))))
            float e * ln2 + p

let private reduceTrig (x: float) : float =
    let k = floorF (x / twoPi + 0.5)
    let mutable r = x - k * twoPi
    if r > pi then r <- r - twoPi
    if r < -pi then r <- r + twoPi
    r

let private sinCore (x: float) : float =
    if isNaN x then x
    else
        let mutable r = reduceTrig x
        let mutable sign = 1.0
        if r < 0.0 then
            r <- -r
            sign <- -1.0
        if r > halfPi then r <- pi - r
        let r2 = r * r
        let p =
            r * (1.0 + r2 * (-0.16666666666666666
                + r2 * (0.008333333333333333
                + r2 * (-0.0001984126984126984
                + r2 * (2.7557319223985893e-6
                + r2 * (-2.505210838544172e-8
                + r2 * 1.6059043836821613e-10))))))
        sign * p

let private cosCore (x: float) : float =
    if isNaN x then x
    else sinCore (x + halfPi)

let private atanCore (x: float) : float =
    if isNaN x then x
    else
        let neg = x < 0.0
        let mutable a = if neg then -x else x
        let inv = a > 1.0
        if inv then a <- 1.0 / a
        let mutable res =
            if a > 0.41421356237309505 then
                // tan(pi/8) reduction: atan(a) = pi/4 + atan((a-1)/(a+1))
                let z = (a - 1.0) / (a + 1.0)
                let z2 = z * z
                0.7853981633974483 + z * (1.0 + z2 * (-0.3333333333333333
                    + z2 * (0.2 + z2 * (-0.14285714285714285
                    + z2 * (0.1111111111111111 + z2 * (-0.09090909090909091
                    + z2 * 0.07692307692307693))))))
            else
                let a2 = a * a
                a * (1.0 + a2 * (-0.3333333333333333
                    + a2 * (0.2 + a2 * (-0.14285714285714285
                    + a2 * (0.1111111111111111 + a2 * (-0.09090909090909091
                    + a2 * 0.07692307692307693))))))
        if inv then res <- halfPi - res
        if neg then -res else res

let private powCore (x: float) (y: float) : float =
    if y = 0.0 then 1.0
    elif x = 1.0 then 1.0
    elif isNaN x || isNaN y then 0.0 / 0.0
    elif x = 0.0 then
        if y > 0.0 then 0.0 else 1.0 / 0.0
    else
        // Fast exact integer exponentiation for small integer powers (e.g. 10^e in parseFloat).
        let yi = int64 y
        if float yi = y && yi >= -1024L && yi <= 1024L then
            let mutable n = if yi < 0L then -yi else yi
            let mutable b = x
            let mutable acc = 1.0
            while n > 0L do
                if (n &&& 1L) <> 0L then acc <- acc * b
                b <- b * b
                n <- n >>> 1
            if yi < 0L then 1.0 / acc else acc
        elif x < 0.0 then
            let fy = floorF y
            if fy = y then
                let p = expCore (y * logCore (-x))
                let odd = (int64 fy &&& 1L) <> 0L
                if odd then -p else p
            else 0.0 / 0.0
        else
            expCore (y * logCore x)

[<NoAllocSysV("arm_libm_sin")>]
let armLibmSin (x: int64) : int64 = toB (sinCore (toF x))

[<NoAllocSysV("arm_libm_cos")>]
let armLibmCos (x: int64) : int64 = toB (cosCore (toF x))

[<NoAllocSysV("arm_libm_tan")>]
let armLibmTan (x: int64) : int64 =
    let f = toF x
    toB (sinCore f / cosCore f)

[<NoAllocSysV("arm_libm_log")>]
let armLibmLog (x: int64) : int64 = toB (logCore (toF x))

[<NoAllocSysV("arm_libm_log2")>]
let armLibmLog2 (x: int64) : int64 = toB (logCore (toF x) * invLn2)

[<NoAllocSysV("arm_libm_log10")>]
let armLibmLog10 (x: int64) : int64 = toB (logCore (toF x) * invLn10)

[<NoAllocSysV("arm_libm_exp")>]
let armLibmExp (x: int64) : int64 = toB (expCore (toF x))

[<NoAllocSysV("arm_libm_cbrt")>]
let armLibmCbrt (x: int64) : int64 =
    let f = toF x
    if f = 0.0 || isNaN f then x
    elif f < 0.0 then toB (-expCore (logCore (-f) / 3.0))
    else toB (expCore (logCore f / 3.0))

[<NoAllocSysV("arm_libm_pow")>]
let armLibmPow (x: int64) (y: int64) : int64 = toB (powCore (toF x) (toF y))

[<NoAllocSysV("arm_libm_atan")>]
let armLibmAtan (x: int64) : int64 = toB (atanCore (toF x))

[<NoAllocSysV("arm_libm_atan2")>]
let armLibmAtan2 (y: int64) (x: int64) : int64 =
    let fy = toF y
    let fx = toF x
    if isNaN fy || isNaN fx then toB (0.0 / 0.0)
    elif fx > 0.0 then toB (atanCore (fy / fx))
    elif fx < 0.0 then
        if fy >= 0.0 then toB (atanCore (fy / fx) + pi)
        else toB (atanCore (fy / fx) - pi)
    else
        if fy > 0.0 then toB halfPi
        elif fy < 0.0 then toB (-halfPi)
        else toB 0.0

[<NoAllocSysV("arm_libm_hypot")>]
let armLibmHypot (x: int64) (y: int64) : int64 =
    let a = absF (toF x)
    let b = absF (toF y)
    let hi = if a > b then a else b
    let lo = if a > b then b else a
    if hi = 0.0 then toB 0.0
    else
        let r = lo / hi
        toB (hi * sqrt (1.0 + r * r))

[<NoAllocSysV("arm_libm_asin")>]
let armLibmAsin (x: int64) : int64 =
    let f = toF x
    if f < -1.0 || f > 1.0 || isNaN f then toB (0.0 / 0.0)
    elif f = 1.0 then toB halfPi
    elif f = -1.0 then toB (-halfPi)
    else toB (atanCore (f / sqrt (1.0 - f * f)))

[<NoAllocSysV("arm_libm_acos")>]
let armLibmAcos (x: int64) : int64 =
    let f = toF x
    if f < -1.0 || f > 1.0 || isNaN f then toB (0.0 / 0.0)
    else toB (halfPi - toF (armLibmAsin x))

[<NoAllocSysV("arm_libm_sinh")>]
let armLibmSinh (x: int64) : int64 =
    let f = toF x
    toB (0.5 * (expCore f - expCore (-f)))

[<NoAllocSysV("arm_libm_cosh")>]
let armLibmCosh (x: int64) : int64 =
    let f = toF x
    toB (0.5 * (expCore f + expCore (-f)))

[<NoAllocSysV("arm_libm_tanh")>]
let armLibmTanh (x: int64) : int64 =
    let f = toF x
    if f > 20.0 then toB 1.0
    elif f < -20.0 then toB (-1.0)
    else
        let e2 = expCore (2.0 * f)
        toB ((e2 - 1.0) / (e2 + 1.0))

[<NoAllocSysV("arm_libm_log1p")>]
let armLibmLog1p (x: int64) : int64 =
    let f = toF x
    if absF f < 1e-8 then toB (f - 0.5 * f * f)
    else toB (logCore (1.0 + f))

[<NoAllocSysV("arm_libm_expm1")>]
let armLibmExpm1 (x: int64) : int64 =
    let f = toF x
    if absF f < 1e-8 then toB (f + 0.5 * f * f)
    else toB (expCore f - 1.0)

[<NoAllocSysV("arm_libm_asinh")>]
let armLibmAsinh (x: int64) : int64 =
    let f = toF x
    if f < 0.0 then toB (-logCore (-f + sqrt (f * f + 1.0)))
    else toB (logCore (f + sqrt (f * f + 1.0)))

[<NoAllocSysV("arm_libm_acosh")>]
let armLibmAcosh (x: int64) : int64 =
    let f = toF x
    if f < 1.0 then toB (0.0 / 0.0)
    else toB (logCore (f + sqrt (f * f - 1.0)))

[<NoAllocSysV("arm_libm_atanh")>]
let armLibmAtanh (x: int64) : int64 =
    let f = toF x
    if f <= -1.0 || f >= 1.0 then toB (0.0 / 0.0)
    else toB (0.5 * logCore ((1.0 + f) / (1.0 - f)))
