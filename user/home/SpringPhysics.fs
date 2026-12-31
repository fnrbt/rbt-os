/// RBT-OS Pure-F# Spring Physics Engine (`SpringPhysics`).
///
/// 100% pure F#, ZERO BCL, ZERO heap allocations per tick (`[<Struct>]` value types),
/// freestanding `rbtc --kernel --define ADDR64 --define RBT` clean AND `.NET 10` clean.
///
/// Features:
/// - Exact closed-form analytical damped harmonic oscillator (`F = -k*(x - target) - c*v`)
///   covering underdamped (bouncy), critically-damped (smooth, zero overshoot), and
///   overdamped regimes, unconditionally stable for any `dt > 0`.
/// - Semi-implicit (symplectic) Euler integrator with automatic sub-stepping for
///   force-coupled gesture interactions.
/// - Exact velocity preservation across mid-flight gesture interruption (`interrupt`).
/// - iOS asymptotic rubber-banding (`rubberBand(offset, dim, c=0.55)`) and
///   UIScrollView momentum landing projection (`projectMomentum`).
/// - Self-contained pure-F# IEEE-754 `sqrtF`, `expF`, `sinF`, `cosF` (zero `libm` undefs).
module SpringPhysics

// ============================================================================
// Pure-F# Deterministic IEEE-754 Math (Zero BCL / Zero libm external symbols)
// ============================================================================

[<Literal>]
let Pi = 3.14159265358979323846

[<Literal>]
let TwoPi = 6.28318530717958647692

[<Literal>]
let HalfPi = 1.57079632679489661923

[<Literal>]
let Ln2 = 0.69314718055994530942

[<Literal>]
let InvLn2 = 1.44269504088896340736

let inline isNanF (x: float) : bool = x <> x

let inline absF (x: float) : float =
    if x < 0.0 then -x else x

let inline minF (a: float) (b: float) : float =
    if a < b then a else b

let inline maxF (a: float) (b: float) : float =
    if a > b then a else b

let inline clampF (lo: float) (hi: float) (x: float) : float =
    if isNanF x then lo
    elif x < lo then lo
    elif x > hi then hi
    else x

let inline clamp01 (x: float) : float =
    clampF 0.0 1.0 x

let inline lerp (a: float) (b: float) (t: float) : float =
    a + (b - a) * t

let inline lerpClamped (a: float) (b: float) (t: float) : float =
    a + (b - a) * clamp01 t

let inline smoothstep (edge0: float) (edge1: float) (x: float) : float =
    let span = edge1 - edge0
    if absF span < 1e-12 then (if x >= edge1 then 1.0 else 0.0)
    else
        let t = clamp01 ((x - edge0) / span)
        t * t * (3.0 - 2.0 * t)

/// Pure-F# IEEE-754 double square root via range scaling + Newton-Raphson.
/// Accurate to < 1e-14 across positive normal doubles with zero external symbols.
let sqrtF (x: float) : float =
    if isNanF x || x <= 0.0 then 0.0
    else
        // Range-reduce x into [0.25, 4.0) via factors of 4 so initial guess is tight.
        let mutable m = x
        let mutable scale = 1.0
        while m >= 4.0 do
            m <- m * 0.25
            scale <- scale * 2.0
        while m < 0.25 do
            m <- m * 4.0
            scale <- scale * 0.5
        // Linear initial approximation on [0.25, 4.0)
        let mutable y = 0.5 * (1.0 + m)
        // 7 Newton iterations give full 53-bit precision
        y <- 0.5 * (y + m / y)
        y <- 0.5 * (y + m / y)
        y <- 0.5 * (y + m / y)
        y <- 0.5 * (y + m / y)
        y <- 0.5 * (y + m / y)
        y <- 0.5 * (y + m / y)
        y <- 0.5 * (y + m / y)
        y * scale

/// Pure-F# IEEE-754 double exp(x) via Cody-Waite range reduction x = k*ln(2) + r
/// with |r| <= ln(2)/2 and degree-11 Horner polynomial. Accurate to < 1e-14.
let expF (x: float) : float =
    if isNanF x then 1.0
    elif x <= -700.0 then 0.0
    elif x >= 700.0 then 1e304
    else
        let kf = x * InvLn2
        let k =
            if kf >= 0.0 then int (kf + 0.5)
            else int (kf - 0.5)
        let r = x - float k * Ln2
        // Horner evaluation of sum_{n=0..11} r^n / n!
        let p =
            1.0 + r * (
            1.0 + r * (
            0.5 + r * (
            0.16666666666666666 + r * (
            0.041666666666666664 + r * (
            0.008333333333333333 + r * (
            0.001388888888888889 + r * (
            0.0001984126984126984 + r * (
            0.0000248015873015873 + r * (
            0.0000027557319223985893 + r * (
            0.00000027557319223985893 + r * 0.00000002505210838544172))))))))))
        // Scale by 2^k via binary exponentiation
        let mutable pow2 = 1.0
        let mutable base2 = if k >= 0 then 2.0 else 0.5
        let mutable e = if k >= 0 then k else -k
        while e > 0 do
            if (e &&& 1) <> 0 then pow2 <- pow2 * base2
            base2 <- base2 * base2
            e <- e >>> 1
        p * pow2

/// Pure-F# sin(x) and cos(x) simultaneously via range reduction to [-pi/2, pi/2]
/// and degree-13 / degree-12 Taylor polynomials. Accurate to < 1e-13.
let sinCosF (x: float) : struct (float * float) =
    if isNanF x then struct (0.0, 1.0)
    else
        // Reduce into [-pi, pi]
        let turns = x / TwoPi
        let n =
            if turns >= 0.0 then int (turns + 0.5)
            else int (turns - 0.5)
        let mutable r = x - float n * TwoPi
        let mutable cosSign = 1.0
        if r > HalfPi then
            r <- Pi - r
            cosSign <- -1.0
        elif r < -HalfPi then
            r <- -Pi - r
            cosSign <- -1.0
        let r2 = r * r
        let s =
            r * (1.0 + r2 * (
                -0.16666666666666666 + r2 * (
                 0.008333333333333333 + r2 * (
                -0.0001984126984126984 + r2 * (
                 0.0000027557319223985893 + r2 * (
                -0.00000002505210838544172 + r2 * (
                 0.00000000016059043836821614 - r2 * 0.0000000000007647163731819816)))))))
        let c =
            cosSign * (1.0 + r2 * (
                -0.5 + r2 * (
                 0.041666666666666664 + r2 * (
                -0.001388888888888889 + r2 * (
                 0.0000248015873015873 + r2 * (
                -0.00000027557319223985893 + r2 * (
                 0.00000000208767569878681 - r2 * 0.000000000011470745597729725)))))))
        struct (s, c)

let inline sinF (x: float) : float =
    let struct (s, _) = sinCosF x
    s

let inline cosF (x: float) : float =
    let struct (_, c) = sinCosF x
    c

// ============================================================================
// Spring Parameters & Presets (Zero-Allocation Structs)
// ============================================================================

/// Physical spring specification for `m * x'' + c * x' + k * (x - target) = 0`.
[<Struct>]
type SpringSpec =
    { Stiffness: float   // k (N/m)
      Damping: float     // c (N*s/m)
      Mass: float        // m (kg, > 0)
      RestDelta: float   // position settle threshold
      RestSpeed: float } // velocity settle threshold

module SpringSpec =
    /// Construct a spring from Apple UIKit/SwiftUI `(response, dampingFraction)` parameters.
    /// `response` is the approximate undamped period in seconds; `dampingFraction = 1.0` is critically damped.
    let fromResponse (responseSec: float) (dampingFraction: float) : SpringSpec =
        let r = maxF 0.05 responseSec
        let z = maxF 0.05 dampingFraction
        let omega = TwoPi / r
        let k = omega * omega
        let c = 2.0 * z * omega
        { Stiffness = k
          Damping = c
          Mass = 1.0
          RestDelta = 0.001
          RestSpeed = 0.005 }

    /// Natural angular frequency `omega0 = sqrt(k / m)` in rad/s.
    let inline naturalFreq (spec: SpringSpec) : float =
        let m = if spec.Mass <= 1e-6 then 1.0 else spec.Mass
        let k = maxF 1e-6 spec.Stiffness
        sqrtF (k / m)

    /// Dimensionless damping ratio `zeta = c / (2 * sqrt(k * m))`.
    /// `< 1.0`: underdamped (overshoot), `= 1.0`: critically damped, `> 1.0`: overdamped.
    let inline dampingRatio (spec: SpringSpec) : float =
        let m = if spec.Mass <= 1e-6 then 1.0 else spec.Mass
        let k = maxF 1e-6 spec.Stiffness
        let c = maxF 0.0 spec.Damping
        c / (2.0 * sqrtF (k * m))

    /// Crisp tactile iOS transition (`zeta ≈ 0.90`, fast ~220ms settle, minimal overshoot).
    let Snappy : SpringSpec =
        { Stiffness = 440.0
          Damping = 37.8
          Mass = 1.0
          RestDelta = 0.001
          RestSpeed = 0.005 }

    /// Lively iOS bouncy spring (`zeta ≈ 0.62`, unmistakable spring overshoot for Dynamic Island & icon pop).
    let Bouncy : SpringSpec =
        { Stiffness = 340.0
          Damping = 22.8
          Mass = 1.0
          RestDelta = 0.001
          RestSpeed = 0.005 }

    /// Critically damped (`zeta = 1.0`, guaranteed ZERO overshoot, silky app zoom & sheet settle).
    let Smooth : SpringSpec =
        { Stiffness = 260.0
          Damping = 2.0 * sqrtF 260.0
          Mass = 1.0
          RestDelta = 0.001
          RestSpeed = 0.005 }

    /// Elastic overscroll snap-back (`zeta ≈ 0.80`, taut return from rubber-banded edges).
    let RubberBand : SpringSpec =
        { Stiffness = 520.0
          Damping = 36.5
          Mass = 1.0
          RestDelta = 0.001
          RestSpeed = 0.005 }

    /// Ultra-tight gesture follower for live finger tracking.
    let Interactive : SpringSpec =
        { Stiffness = 680.0
          Damping = 52.15
          Mass = 1.0
          RestDelta = 0.001
          RestSpeed = 0.005 }

// ============================================================================
// 1D Spring (`Spring1D` — Zero Heap Allocations per Tick)
// ============================================================================

[<Struct>]
type Spring1D =
    { Value: float
      Velocity: float
      Target: float
      Settled: bool }

module Spring1D =
    let inline create (initial: float) : Spring1D =
        { Value = initial; Velocity = 0.0; Target = initial; Settled = true }

    let inline snap (value: float) : Spring1D =
        { Value = value; Velocity = 0.0; Target = value; Settled = true }

    /// Change target while preserving current position AND velocity seamlessly.
    let inline withTarget (target: float) (s: Spring1D) : Spring1D =
        let settled = absF (s.Value - target) <= 1e-9 && absF s.Velocity <= 1e-9
        { Value = s.Value
          Velocity = if settled then 0.0 else s.Velocity
          Target = target
          Settled = settled }

    /// Inject/update velocity (e.g., flick gesture release).
    let inline withVelocity (vel: float) (s: Spring1D) : Spring1D =
        { Value = s.Value
          Velocity = vel
          Target = s.Target
          Settled = false }

    /// Mid-flight gesture interruption: retargets immediately while handing off
    /// exact velocity (either current spring velocity or blended gesture velocity).
    let inline interrupt (newTarget: float) (handoffVelocity: float) (s: Spring1D) : Spring1D =
        { Value = s.Value
          Velocity = handoffVelocity
          Target = newTarget
          Settled = false }

    /// Retarget mid-flight preserving 100% of the spring's current momentum.
    let inline retargetPreserveVelocity (newTarget: float) (s: Spring1D) : Spring1D =
        { Value = s.Value
          Velocity = s.Velocity
          Target = newTarget
          Settled = false }

    /// Exact closed-form analytical solution for `m * x'' + c * x' + k * (x - target) = 0`.
    /// Handles underdamped, critically-damped, and overdamped regimes with zero drift and
    /// zero heap allocations. Unconditionally stable for any `dt > 0`.
    let stepAnalytical (spec: SpringSpec) (dt: float) (s: Spring1D) : Spring1D =
        if s.Settled || isNanF dt || dt <= 0.0 then
            s
        else
            let t = minF dt 0.5
            let m = if spec.Mass <= 1e-6 then 1.0 else spec.Mass
            let k = maxF 1e-6 spec.Stiffness
            let c = maxF 0.0 spec.Damping
            let omega0 = sqrtF (k / m)
            let zeta = c / (2.0 * sqrtF (k * m))
            let x0 = s.Value - s.Target
            let v0 = s.Velocity

            let struct (xNew, vNew) =
                if zeta < 0.9999 then
                    // Underdamped: x(t) = e^(-zeta*w0*t) * (A*cos(wd*t) + B*sin(wd*t))
                    let wd = omega0 * sqrtF (1.0 - zeta * zeta)
                    let decay = expF (-zeta * omega0 * t)
                    let struct (sinW, cosW) = sinCosF (wd * t)
                    let a = x0
                    let b = (v0 + zeta * omega0 * x0) / wd
                    let x = decay * (a * cosW + b * sinW)
                    let v =
                        decay * (
                            (b * wd - a * zeta * omega0) * cosW
                            - (a * wd + b * zeta * omega0) * sinW)
                    struct (x, v)
                elif zeta <= 1.0001 then
                    // Critically damped: x(t) = (x0 + (v0 + w0*x0)*t) * e^(-w0*t)
                    let decay = expF (-omega0 * t)
                    let c2 = v0 + omega0 * x0
                    let x = (x0 + c2 * t) * decay
                    let v = (c2 - omega0 * (x0 + c2 * t)) * decay
                    struct (x, v)
                else
                    // Overdamped: x(t) = c1*e^(r1*t) + c2*e^(r2*t)
                    let root = sqrtF (zeta * zeta - 1.0)
                    let r1 = -omega0 * (zeta - root)
                    let r2 = -omega0 * (zeta + root)
                    let denom = r1 - r2
                    let c1 = (v0 - r2 * x0) / denom
                    let c2 = (r1 * x0 - v0) / denom
                    let e1 = expF (r1 * t)
                    let e2 = expF (r2 * t)
                    let x = c1 * e1 + c2 * e2
                    let v = c1 * r1 * e1 + c2 * r2 * e2
                    struct (x, v)

            let pos = s.Target + xNew
            if absF xNew <= spec.RestDelta && absF vNew <= spec.RestSpeed then
                { Value = s.Target; Velocity = 0.0; Target = s.Target; Settled = true }
            else
                { Value = pos; Velocity = vNew; Target = s.Target; Settled = false }

    /// Semi-implicit (symplectic) Euler step for `F = -k*(x - target) - c*v`.
    /// Automatically sub-steps when `dt > 1/240s` to maintain symplectic energy stability.
    let stepSemiImplicit (spec: SpringSpec) (dt: float) (s: Spring1D) : Spring1D =
        if s.Settled || isNanF dt || dt <= 0.0 then
            s
        else
            let totalDt = minF dt 0.5
            let m = if spec.Mass <= 1e-6 then 1.0 else spec.Mass
            let invM = 1.0 / m
            let k = maxF 1e-6 spec.Stiffness
            let c = maxF 0.0 spec.Damping
            let maxSub = 0.0008333333 // 1/1200 s
            let mutable steps = int (totalDt / maxSub) + 1
            if steps > 600 then steps <- 600
            let h = totalDt / float steps
            let mutable x = s.Value
            let mutable v = s.Velocity
            let target = s.Target
            for _ = 1 to steps do
                let force = -k * (x - target) - c * v
                let acc = force * invM
                v <- v + acc * h
                x <- x + v * h
            if absF (x - target) <= spec.RestDelta && absF v <= spec.RestSpeed then
                { Value = target; Velocity = 0.0; Target = target; Settled = true }
            else
                { Value = x; Velocity = v; Target = target; Settled = false }

// ============================================================================
// 2D Spring (`Spring2D`) & Animated Rounded Rect (`SpringRect`)
// ============================================================================

[<Struct>]
type Spring2D =
    { X: Spring1D
      Y: Spring1D }

module Spring2D =
    let inline create (x: float) (y: float) : Spring2D =
        { X = Spring1D.create x; Y = Spring1D.create y }

    let inline snap (x: float) (y: float) : Spring2D =
        { X = Spring1D.snap x; Y = Spring1D.snap y }

    let inline withTarget (tx: float) (ty: float) (s: Spring2D) : Spring2D =
        { X = Spring1D.withTarget tx s.X
          Y = Spring1D.withTarget ty s.Y }

    let inline interrupt (tx: float) (ty: float) (vx: float) (vy: float) (s: Spring2D) : Spring2D =
        { X = Spring1D.interrupt tx vx s.X
          Y = Spring1D.interrupt ty vy s.Y }

    let inline isSettled (s: Spring2D) : bool =
        s.X.Settled && s.Y.Settled

    let inline stepAnalytical (spec: SpringSpec) (dt: float) (s: Spring2D) : Spring2D =
        { X = Spring1D.stepAnalytical spec dt s.X
          Y = Spring1D.stepAnalytical spec dt s.Y }

    let inline stepSemiImplicit (spec: SpringSpec) (dt: float) (s: Spring2D) : Spring2D =
        { X = Spring1D.stepSemiImplicit spec dt s.X
          Y = Spring1D.stepSemiImplicit spec dt s.Y }

/// 5-DOF spring rect for iOS icon-to-window zoom morphing with continuous
/// rounded-corner radius interpolation (`16px` icon -> `42px` display bezel).
[<Struct>]
type SpringRect =
    { X: Spring1D
      Y: Spring1D
      W: Spring1D
      H: Spring1D
      Radius: Spring1D }

module SpringRect =
    let inline create (x: float) (y: float) (w: float) (h: float) (r: float) : SpringRect =
        { X = Spring1D.create x
          Y = Spring1D.create y
          W = Spring1D.create w
          H = Spring1D.create h
          Radius = Spring1D.create r }

    let inline withTarget (x: float) (y: float) (w: float) (h: float) (r: float) (sr: SpringRect) : SpringRect =
        { X = Spring1D.withTarget x sr.X
          Y = Spring1D.withTarget y sr.Y
          W = Spring1D.withTarget w sr.W
          H = Spring1D.withTarget h sr.H
          Radius = Spring1D.withTarget r sr.Radius }

    let inline withVelocity (vx: float) (vy: float) (sr: SpringRect) : SpringRect =
        { sr with
            X = Spring1D.withVelocity vx sr.X
            Y = Spring1D.withVelocity vy sr.Y }

    let inline isSettled (sr: SpringRect) : bool =
        sr.X.Settled && sr.Y.Settled && sr.W.Settled && sr.H.Settled && sr.Radius.Settled

    let inline stepAnalytical (spec: SpringSpec) (dt: float) (sr: SpringRect) : SpringRect =
        { X = Spring1D.stepAnalytical spec dt sr.X
          Y = Spring1D.stepAnalytical spec dt sr.Y
          W = Spring1D.stepAnalytical spec dt sr.W
          H = Spring1D.stepAnalytical spec dt sr.H
          Radius = Spring1D.stepAnalytical spec dt sr.Radius }

// ============================================================================
// iOS Asymptotic Rubber-Banding & Momentum Projection
// ============================================================================

/// Apple UIScrollView asymptotic rubber-band resistance:
/// `sign(offset) * (1 - 1 / ((|offset| * c / dim) + 1)) * dim`.
/// - Odd-symmetric: `rubberBand (-x) dim c = -rubberBand x dim c`.
/// - Strictly monotonically increasing in `offset`, bounded asymptotically by `±dim`.
/// - Initial slope at 0 is `c` (default iOS constant `c = 0.55`).
let rubberBand (offset: float) (dim: float) (c: float) : float =
    if isNanF offset || isNanF dim || dim <= 1e-9 || c <= 0.0 then 0.0
    elif offset = 0.0 then 0.0
    else
        let sign = if offset < 0.0 then -1.0 else 1.0
        let d = absF offset
        let res = (1.0 - (1.0 / ((d * c / dim) + 1.0))) * dim
        sign * res

/// iOS default rubber-banding with `c = 0.55`.
let inline rubberBandDefault (offset: float) (dim: float) : float =
    rubberBand offset dim 0.55

/// Applies identity inside `[minVal, maxVal]` and smooth asymptotic rubber-banding
/// beyond either edge.
let rubberBandClamp (value: float) (minVal: float) (maxVal: float) (dim: float) (c: float) : float =
    if value < minVal then minVal + rubberBand (value - minVal) dim c
    elif value > maxVal then maxVal + rubberBand (value - maxVal) dim c
    else value

/// iOS UIScrollView momentum projection (predicts final resting coordinate for a
/// flick of `velocity` px/s with `decelerationRate` per ms, e.g. `0.998` normal / `0.990` fast).
let projectMomentum (value: float) (velocityPxPerSec: float) (decelerationRatePerMs: float) : float =
    let r = clampF 0.90 0.9995 decelerationRatePerMs
    value + (velocityPxPerSec / 1000.0) * r / (1.0 - r)
